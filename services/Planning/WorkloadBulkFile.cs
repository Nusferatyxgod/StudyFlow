using System.Globalization;
using System.Text.Json;

sealed record BulkWorkloadRow(int Row, string Group, string Subject, string Kind, int? AcademicHours,
    string Teacher, string[] Equipment, int? Subgroup, List<string> Errors);
sealed record BulkWorkloadRule(int Row, string Subject, string Kind, string[] Equipment);
sealed record BulkWorkloadFile(BulkWorkloadRow[] Rows, BulkWorkloadRule[] Requirements);

static class WorkloadBulkFile
{
    internal const int MaxFileBytes = 4 * 1024 * 1024;
    internal const int MaxRequestBytes = MaxFileBytes + 64 * 1024;
    private const int MaxRows = 1000;
    private const string Group = "Группа", Subject = "Дисциплина", Kind = "Вид занятия", Hours = "Учебные часы",
        Teacher = "Преподаватель", Equipment = "Оборудование", Subgroup = "Подгруппа";
    private static readonly string[] LoadHeaders = [Group, Subject, Kind, Hours, Teacher];
    private static readonly string[] RuleHeaders = [Subject, Kind, Equipment];

    internal static BulkWorkloadFile Read(byte[] data, string extension, CancellationToken ct)
    {
        if (data.Length == 0 || data.Length > MaxFileBytes) throw new InvalidDataException("Выберите непустой файл размером не более 4 МиБ.");
        var result = extension switch {
            ".xlsx" => ReadExcel(data, ct),
            ".json" => ReadJson(data, ct),
            _ => throw new InvalidDataException("Поддерживаются только файлы .xlsx и .json.")
        };
        if (result.Rows.Length is < 1 or > MaxRows || result.Requirements.Length > MaxRows)
            throw new InvalidDataException("В файле должна быть от 1 до 1000 строк нагрузки и не более 1000 правил оборудования.");
        return result;
    }

    private static BulkWorkloadFile ReadExcel(byte[] data, CancellationToken ct)
    {
        var sheet = ExcelScheduleSheet.Read(data, ct, new("Нагрузка", 1), requiredTitles: LoadHeaders);
        var rules = ExcelScheduleSheet.Read(data, ct, new("Требования", 1), requiredTitles: RuleHeaders, allowMissingSheet: true, allowEmptyRows: true);
        CheckHeaders(sheet, [..LoadHeaders, Equipment, Subgroup]);
        CheckHeaders(rules, RuleHeaders);
        static string Cell(ExcelScheduleSheet.Row row, string key) => row.Cells.TryGetValue(key, out var cell) ? cell.Value.Trim() : "";
        static string[] Split(string value) => value.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        BulkWorkloadRow InRow(ExcelScheduleSheet.Row row)
        {
            var errors = new List<string>();
            int? Integer(string key)
            {
                var text = Cell(row, key);
                if (text.Length == 0) return null;
                if (decimal.TryParse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
                    && number == decimal.Truncate(number) && number is >= int.MinValue and <= int.MaxValue)
                    return (int)number;
                errors.Add($"«{key}»: укажите целое число."); return null;
            }
            return new(row.Number, Cell(row, Group), Cell(row, Subject), Cell(row, Kind), Integer(Hours), Cell(row, Teacher),
                Split(Cell(row, Equipment)), Integer(Subgroup), errors);
        }
        return new(sheet.Rows.Select(InRow).ToArray(), rules.Rows.Select(row =>
            new BulkWorkloadRule(row.Number, Cell(row, Subject), Cell(row, Kind), Split(Cell(row, Equipment)))).ToArray());
    }

    private static void CheckHeaders(ExcelScheduleSheet.Sheet sheet, string[] allowed)
    {
        foreach (var label in sheet.Columns.Values)
            if (!allowed.Contains(label, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException($"Лист «{sheet.Name}»: неизвестный столбец «{label}».");
    }

    private static BulkWorkloadFile ReadJson(byte[] data, CancellationToken ct)
    {
        ReadOnlyMemory<byte> bytes = data;
        if (bytes.Span.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) bytes = bytes[3..];
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 12 });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("rows", out var entries) || entries.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("JSON должен содержать массив rows.");
        if (entries.GetArrayLength() > MaxRows)
            throw new InvalidDataException("Допускается не более 1000 строк нагрузки.");
        if (Unexpected(root, ["rows", "requirements"], out var top))
            throw new InvalidDataException($"Неизвестное или повторное поле JSON «{top}».");
        var rows = new List<BulkWorkloadRow>(entries.GetArrayLength());
        foreach (var row in entries.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            var number = rows.Count + 1;
            var errors = new List<string>();
            if (row.ValueKind != JsonValueKind.Object)
            {
                rows.Add(new(number, "", "", "", null, "", [], null, ["Строка должна быть объектом JSON."])); continue;
            }
            if (Unexpected(row, ["group","subject","kind","academicHours","teacher","equipment","subgroup"], out var property))
                errors.Add($"Неизвестное или повторное поле «{property}».");
            rows.Add(new(number, Text(row,"group",Group,errors), Text(row,"subject",Subject,errors), Text(row,"kind",Kind,errors),
                Integer(row,"academicHours",Hours,errors), Text(row,"teacher",Teacher,errors), EquipmentNames(row,errors),
                Integer(row,"subgroup",Subgroup,errors), errors));
        }
        var rules = new List<BulkWorkloadRule>();
        if (root.TryGetProperty("requirements", out var rulesJson))
        {
            if (rulesJson.ValueKind != JsonValueKind.Array || rulesJson.GetArrayLength() > MaxRows)
                throw new InvalidDataException("requirements должен быть массивом не более чем из 1000 правил.");
            foreach (var rule in rulesJson.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                var number = rules.Count + 1;
                if (rule.ValueKind != JsonValueKind.Object || Unexpected(rule, ["subject", "kind", "equipment"], out _))
                    throw new InvalidDataException($"Правило оборудования {number}: укажите subject, kind, equipment.");
                var errors = new List<string>();
                var subject = Text(rule, "subject", Subject, errors); var kind = Text(rule, "kind", Kind, errors);
                var equipment = EquipmentNames(rule, errors);
                if (errors.Count > 0) throw new InvalidDataException($"Правило оборудования {number}: {string.Join(" ", errors)}");
                rules.Add(new(number, subject, kind, equipment));
            }
        }
        return new(rows.ToArray(), rules.ToArray());
    }

    private static bool Unexpected(JsonElement value, string[] fields, out string property)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in value.EnumerateObject())
            if (!fields.Contains(part.Name, StringComparer.Ordinal) || !seen.Add(part.Name))
            {
                property = part.Name.Length > 100 ? part.Name[..100] : part.Name;
                return true;
            }
        property = ""; return false;
    }

    private static string Text(JsonElement row, string field, string label, List<string> errors)
    {
        if (!row.TryGetProperty(field, out var value)) return "";
        if (value.ValueKind == JsonValueKind.String) return value.GetString()!.Trim();
        errors.Add($"«{label}»: ожидается текст."); return "";
    }

    private static int? Integer(JsonElement row, string field, string label, List<string> errors)
    {
        if (!row.TryGetProperty(field, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)) return number;
        errors.Add($"«{label}»: ожидается целое число."); return null;
    }

    private static string[] EquipmentNames(JsonElement row, List<string> errors)
    {
        if (!row.TryGetProperty("equipment", out var value)) return [];
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 100)
        {
            errors.Add("«Оборудование»: ожидается массив до 100 названий."); return [];
        }
        var result = new List<string>();
        foreach (var element in value.EnumerateArray())
            if (element.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(element.GetString()))
                result.Add(element.GetString()!.Trim());
            else errors.Add("«Оборудование»: каждое название должно быть непустым текстом.");
        return result.ToArray();
    }
}
