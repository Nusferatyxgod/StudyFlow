using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using Microsoft.AspNetCore.Http.Features;
using Npgsql;
using NpgsqlTypes;

sealed record BulkWorkloadPreviewRow(int Row, string Group, string Subject, string Kind, int? AcademicHours,
    int? Pairs, string Teacher, string[] Equipment, int Subgroup, string[] Errors);
sealed record BulkWorkloadPreview(BulkWorkloadPreviewRow[] Items, int ValidCount, int ErrorCount, int TotalPairs, string? PreviewToken);

// Bulk import never changes catalog entries or invokes the scheduler. Drafts and publication remain separate.
sealed class WorkloadBulkStore(NpgsqlDataSource source, CatalogClient catalog, IConfiguration configuration)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Request(BulkWorkloadFile File, string FileHash, DateOnly From, DateOnly To, string? Token);
    private sealed record Prepared(BulkWorkloadRow Row, WorkloadInput? Input, string? Fingerprint,
        string Group, string Subject, string Teacher, string[] Equipment, List<string> Errors);

    public async Task<IResult> Handle(bool apply, HttpContext http, CancellationToken ct)
    {
        Request request;
        try { request = await ReadRequest(http, apply, ct); }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        { return Results.Json(new { message = "Файл нагрузки превышает 4 МиБ." }, statusCode: 413); }
        catch (InvalidDataException e) { return Results.BadRequest(new { message = e.Message }); }
        catch (Exception e) when (e is JsonException or XmlException or InvalidOperationException or FormatException or ArgumentException)
        { return Results.BadRequest(new { message = "Не удалось прочитать таблицу нагрузки или JSON. Проверьте формат файла." }); }

        var catalogData = await catalog.ReadAsync(http, ct);
        Prepared[] rows;
        try { rows = Prepare(request, catalogData, ct); }
        catch (InvalidDataException e) { return Results.BadRequest(new { message = e.Message }); }

        await using var connection = await source.OpenConnectionAsync(ct);
        if (!apply)
        {
            await ReadDuplicates(connection, null, request, rows, ct);
            return Results.Ok(Preview(request, rows, http));
        }

        await using var tx = await connection.BeginTransactionAsync(ct);
        await PlanningStore.Lock(connection, tx, ct);
        await ReadDuplicates(connection, tx, request, rows, ct);
        var preview = Preview(request, rows, http);
        if (preview.PreviewToken is null || !TokensMatch(preview.PreviewToken, request.Token))
            return Results.Conflict(new { message = "Файл, настройки или данные изменились после проверки. Проверьте файл заново. Ничего не добавлено.", preview });

        var ids = new List<int>(rows.Length);
        await using (var command = new NpgsqlCommand(
            "INSERT INTO planning_workload(payload,bulk_fingerprint) VALUES($1,$2) RETURNING id", connection, tx))
        {
            command.Parameters.Add(new() { NpgsqlDbType = NpgsqlDbType.Jsonb });
            command.Parameters.Add(new() { NpgsqlDbType = NpgsqlDbType.Text });
            foreach (var row in rows)
            {
                command.Parameters[0].Value = JsonSerializer.Serialize(row.Input, Json);
                command.Parameters[1].Value = row.Fingerprint!;
                ids.Add((int)(await command.ExecuteScalarAsync(ct))!);
            }
        }
        await tx.CommitAsync(ct);
        return Results.Ok(new { createdCount = ids.Count, totalPairs = preview.TotalPairs, ids });
    }

    private static async Task<Request> ReadRequest(HttpContext http, bool apply, CancellationToken ct)
    {
        var size = http.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (size is { IsReadOnly: false }) size.MaxRequestBodySize = WorkloadBulkFile.MaxRequestBytes;
        if (http.Request.ContentLength > WorkloadBulkFile.MaxRequestBytes)
            throw new BadHttpRequestException("Файл слишком большой.", StatusCodes.Status413PayloadTooLarge);
        if (!http.Request.HasFormContentType || !http.Request.ContentType!.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Отправьте файл, начало и конец периода как форму multipart.");
        var form = await http.Request.ReadFormAsync(ct);
        var file = form.Files.GetFile("file");
        if (form.Files.Count != 1 || file is null || file.Length == 0)
            throw new InvalidDataException("Выберите один непустой файл .xlsx или .json.");
        if (file.Length > WorkloadBulkFile.MaxFileBytes)
            throw new BadHttpRequestException("Файл слишком большой.", StatusCodes.Status413PayloadTooLarge);
        if (form["from"].Count != 1 || form["to"].Count != 1 ||
            !DateOnly.TryParseExact(form["from"].ToString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from) ||
            !DateOnly.TryParseExact(form["to"].ToString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to) ||
            from.Year is < 2000 or > 2100 || to.Year is < 2000 or > 2100 || from > to)
            throw new InvalidDataException("Укажите общий период: конец не раньше начала, формат ГГГГ-ММ-ДД.");
        var token = apply ? form["previewToken"].ToString() : null;
        if (apply && (form["previewToken"].Count != 1 || token is not { Length: 64 } || !token.All(Uri.IsHexDigit)))
            throw new InvalidDataException("Сначала выполните проверку файла и получите код подтверждения.");
        using var stream = new MemoryStream((int)file.Length);
        await file.CopyToAsync(stream, ct);
        var bytes = stream.ToArray();
        return new(WorkloadBulkFile.Read(bytes, Path.GetExtension(file.FileName).ToLowerInvariant(), ct),
            Convert.ToHexString(SHA256.HashData(bytes)), from, to, token);
    }

    private static string Key(string value) => string.Join(' ', value.Split((char[]?)null,
        StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    private static bool NameValid(string value, int max = 2000) =>
        value.Length <= max && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    private static Prepared[] Prepare(Request request, Dictionary<string, CatalogItem[]> data, CancellationToken ct)
    {
        Dictionary<string, CatalogItem[]> Lookup(string kind) => data[kind].GroupBy(x => Key(x.Name))
            .ToDictionary(x => x.Key, x => x.ToArray(), StringComparer.Ordinal);
        var groups = Lookup("groups"); var subjects = Lookup("subjects"); var teachers = Lookup("teachers"); var equipment = Lookup("equipment");

        static CatalogItem? Find(Dictionary<string, CatalogItem[]> index, string name, string type, List<string> errors)
        {
            if (!NameValid(name)) { errors.Add($"«{type}»: укажите непустое название до 2000 символов."); return null; }
            if (!index.TryGetValue(Key(name), out var matches)) { errors.Add($"«{type}»: «{name}» нет в справочнике."); return null; }
            if (matches.Length != 1) { errors.Add($"«{type}»: несколько совпадений для «{name}». Уточните названия в справочнике."); return null; }
            return matches[0];
        }

        var rules = new Dictionary<(string Subject,string Kind), string[]>();
        foreach (var rule in request.File.Requirements)
        {
            ct.ThrowIfCancellationRequested();
            var errors = new List<string>();
            Find(subjects, rule.Subject, "Дисциплина", errors);
            if (!NameValid(rule.Kind, 100)) errors.Add("«Вид занятия»: укажите непустое название до 100 символов.");
            if (rule.Equipment.Length is < 1 or > 100) errors.Add("Укажите от 1 до 100 названий оборудования.");
            foreach (var name in rule.Equipment.Take(100).DistinctBy(Key)) Find(equipment, name, "Оборудование", errors);
            if (errors.Count > 0) throw new InvalidDataException($"Требования, строка {rule.Row}: {string.Join(" ", errors)}");
            if (!rules.TryAdd((Key(rule.Subject), Key(rule.Kind)), rule.Equipment))
                throw new InvalidDataException($"Требования, строка {rule.Row}: повторяется правило для дисциплины и вида занятия.");
        }

        var rows = new List<Prepared>(request.File.Rows.Length);
        foreach (var row in request.File.Rows)
        {
            ct.ThrowIfCancellationRequested();
            var errors = new List<string>(row.Errors);
            var group = Find(groups, row.Group, "Группа", errors);
            var subject = Find(subjects, row.Subject, "Дисциплина", errors);
            var teacher = Find(teachers, row.Teacher, "Преподаватель", errors);
            if (teacher is not null && subject is not null && !(teacher.SubjectIds ?? []).Contains(subject.Id))
                errors.Add("Преподаватель не закреплён за этой дисциплиной в справочнике.");
            if (!NameValid(row.Kind, 100)) errors.Add("«Вид занятия»: укажите непустое название до 100 символов.");
            if (row.AcademicHours is not { } hours || hours is < 2 or > 2000 || hours % 2 != 0)
                errors.Add("«Учебные часы»: укажите чётное целое число от 2 до 2000. Одна пара — 2 учебных часа.");
            if (row.Subgroup is < 0 or > 100) errors.Add("«Подгруппа»: укажите целое число от 0 до 100. 0 — вся группа.");
            var names = row.Equipment.Concat(rules.GetValueOrDefault((Key(row.Subject), Key(row.Kind))) ?? [])
                .DistinctBy(Key).ToArray();
            if (names.Length > 100) errors.Add("Укажите не более 100 видов оборудования с учётом требований.");
            var resolved = names.Take(100).Select(name => Find(equipment, name, "Оборудование", errors)).ToArray();
            var labels = names.Take(100).Select((name,index) => resolved[index]?.Name ?? name).ToArray();
            WorkloadInput? input = errors.Count == 0 ? new(row.Kind, subject!.Id, [new(group!.Id, row.Subgroup ?? 0)],
                [teacher!.Id], request.From, request.To, row.AcademicHours!.Value / 2, 90,
                resolved.Select(x => x!.Id).Distinct().Order().ToArray()) : null;
            rows.Add(new(row, input, input is null ? null : Fingerprint(input), group?.Name ?? row.Group, subject?.Name ?? row.Subject,
                teacher?.Name ?? row.Teacher, labels, errors));
        }
        foreach (var duplicates in rows.Where(x => x.Fingerprint is not null).GroupBy(x => x.Fingerprint).Where(x => x.Count() > 1))
        {
            var rowNumbers = string.Join(", ", duplicates.Take(10).Select(x => x.Row.Row)) + (duplicates.Count() > 10 ? "…" : "");
            foreach (var row in duplicates) row.Errors.Add($"Эта нагрузка повторяется внутри файла (строки {rowNumbers}).");
        }
        return rows.ToArray();
    }

    private static string Fingerprint(WorkloadInput input) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            kind = Key(input.Kind), input.SubjectId, input.Participants, teachers = input.TeacherIds.Order(),
            input.From, input.To, input.LessonCount, input.DurationMinutes, equipment = input.EquipmentIds.Order()
        }, Json)));

    private static async Task ReadDuplicates(NpgsqlConnection connection, NpgsqlTransaction? tx, Request request, Prepared[] rows, CancellationToken ct)
    {
        var keys = rows.Where(x => x.Fingerprint is not null).Select(x => x.Fingerprint!).Distinct().ToArray();
        if (keys.Length == 0) return;
        await using var command = new NpgsqlCommand("""
            SELECT bulk_fingerprint, payload::text FROM planning_workload
            WHERE bulk_fingerprint=ANY($1) OR (payload->>'from'=$2 AND payload->>'to'=$3)
            """, connection, tx);
        command.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Text, keys);
        command.Parameters.AddWithValue(request.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue(request.To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        var existing = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (!reader.IsDBNull(0)) existing.Add(reader.GetString(0));
            var input = JsonSerializer.Deserialize<WorkloadInput>(reader.GetString(1), Json);
            if (input is { Participants.Length: 1, TeacherIds.Length: 1, MaxPerWeek: null, WeekTargets: null, WeekLabels: null })
                existing.Add(Fingerprint(input));
        }
        foreach (var row in rows)
            if (row.Fingerprint is { } key && existing.Contains(key))
                row.Errors.Add("Такая строка нагрузки уже сохранена. Повторно добавлять её нельзя.");
    }

    private BulkWorkloadPreview Preview(Request request, Prepared[] rows, HttpContext http)
    {
        var items = rows.Select(x => new BulkWorkloadPreviewRow(x.Row.Row, x.Group, x.Subject, x.Row.Kind, x.Row.AcademicHours,
            x.Row.AcademicHours is >= 2 and <= 2000 && x.Row.AcademicHours % 2 == 0 ? x.Row.AcademicHours / 2 : null,
            x.Teacher, x.Equipment, x.Row.Subgroup ?? 0, x.Errors.ToArray())).ToArray();
        var valid = items.Count(x => x.Errors.Length == 0);
        string? token = null;
        if (valid == items.Length)
        {
            // No draft/state written during preview. The signed token binds exact bytes, period,
            // resolved resource IDs and visible labels, and the caller's authenticated session.
            var material = JsonSerializer.SerializeToUtf8Bytes(new {
                request.FileHash, request.From, request.To, items,
                fingerprints = rows.Select(x => x.Fingerprint),
                session = http.Request.Headers.Authorization.ToString()
            }, Json);
            token = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(configuration["Publication:Key"]!), material));
        }
        return new(items, valid, items.Length - valid, items.Where(x => x.Errors.Length == 0).Sum(x => x.Pairs ?? 0), token);
    }

    private static bool TokensMatch(string expected, string? received) =>
        received is { Length: 64 } && received.All(Uri.IsHexDigit) &&
        CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expected), Convert.FromHexString(received));
}
