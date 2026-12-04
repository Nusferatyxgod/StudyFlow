using System.Globalization;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

static class ExcelScheduleSheet
{
    internal const int MaxBytes = 16 * 1024 * 1024;
    private const long MaxExpandedBytes = 64L * 1024 * 1024;
    private const int MaxRows = 10_000;
    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Relationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Package = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    internal record Cell(string Value, bool Numeric = false, bool Boolean = false);
    internal static readonly string[] Required = ["Дата", "Начало", "Конец", "Группа", "Дисциплина"];
    internal static readonly string[] Optional = ["Подгруппа", "Вид занятия", "Преподаватель", "Аудитория", "Код общей пары",
        "Номер пары", "Тип недели", "Замена", "Площадка", "Корпус", "Комментарий"];
    internal record Options(string Sheet, int HeaderRow, Dictionary<string, string>? Mapping = null);
    internal record Row(int Number, Dictionary<string, Cell> Cells, Dictionary<string, Cell> SourceCells);
    internal record Sheet(string[] Sheets, string Name, int HeaderRow, Dictionary<string, string> Columns, Row[] Rows, bool Date1904);

    internal static Sheet Read(byte[] file, CancellationToken ct, Options? options = null, bool inspect = false,
        IReadOnlyCollection<string>? requiredTitles = null, bool allowMissingSheet = false, bool allowEmptyRows = false)
    {
        if (file.Length is 0 or > MaxBytes) throw new InvalidDataException("Выберите книгу Excel размером до 16 МиБ.");
        using var content = new MemoryStream(file, false);
        using var zip = new ZipArchive(content, ZipArchiveMode.Read);
        if (zip.Entries.Count > 256 || zip.Entries.Any(entry => entry.Length > MaxExpandedBytes) ||
            zip.Entries.Sum(entry => entry.Length) > MaxExpandedBytes || zip.Entries.Select(entry => entry.FullName).Distinct().Count() != zip.Entries.Count)
            throw new InvalidDataException("Книга превышает допустимый объём после распаковки или содержит повторные части.");

        XElement ReadPart(string path)
        {
            using var stream = (zip.GetEntry(path) ?? throw new InvalidDataException("В книге Excel отсутствует обязательная часть.")).Open();
            using var reader = XmlReader.Create(stream, new XmlReaderSettings {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxExpandedBytes,
            });
            return XElement.Load(reader);
        }

        var book = ReadPart("xl/workbook.xml");
        var headerRow = options?.HeaderRow ?? 1;
        if (headerRow is < 1 or > 1000) throw new InvalidDataException("Для строки заголовков укажите номер от 1 до 1000.");
        var visible = book.Element(Main + "sheets")?.Elements(Main + "sheet")
            .Where(entry => entry.Attribute("state") is null or { Value: "visible" })
            .ToArray() ?? [];
        var sheets = visible.Select(entry => (string?)entry.Attribute("name") ?? "").ToArray();
        var name = options?.Sheet;
        if (string.IsNullOrWhiteSpace(name))
            name = sheets.FirstOrDefault(title => string.Equals(title, "Расписание", StringComparison.OrdinalIgnoreCase))
                ?? (inspect ? sheets.FirstOrDefault() : null);
        var sheet = visible.SingleOrDefault(entry => (string?)entry.Attribute("name") == name);
        if (sheet is null)
        {
            if (allowMissingSheet && name is not null) return new(sheets, name, 0, [], [], false);
            throw new InvalidDataException(name is null ? "Выберите видимый лист расписания в книге." : $"Не найден видимый лист «{name}».");
        }
        var date1904 = (string?)book.Element(Main + "workbookPr")?.Attribute("date1904") is "1" or "true";
        if (inspect && string.IsNullOrWhiteSpace(options?.Sheet)) return new(sheets, name!, 0, [], [], date1904);
        var relations = ReadPart("xl/_rels/workbook.xml.rels").Elements(Package + "Relationship").ToArray();
        string PartPath(XElement relation)
        {
            var target = (string?)relation.Attribute("Target") ?? "";
            var path = target.StartsWith('/') ? target[1..] : "xl/" + target;
            if ((string?)relation.Attribute("TargetMode") == "External" || !path.StartsWith("xl/", StringComparison.Ordinal))
                throw new InvalidDataException("Лист расписания должен находиться внутри книги.");
            JsonDatasetImport.ValidatePath(path);
            return path;
        }
        var sheetPart = relations.SingleOrDefault(rel => (string?)rel.Attribute("Id") == (string?)sheet.Attribute(Relationships + "id") &&
            (string?)rel.Attribute("Type") == Relationships.NamespaceName + "/worksheet")
            ?? throw new InvalidDataException("Лист «Расписание» не является таблицей Excel.");
        var stringsPart = relations.SingleOrDefault(rel => (string?)rel.Attribute("Type") == Relationships.NamespaceName + "/sharedStrings");
        string Text(XElement? node) => node is null ? "" : string.Concat(node.Elements(Main + "t").Concat(
            node.Elements(Main + "r").SelectMany(run => run.Elements(Main + "t"))).Select(value => value.Value));
        var strings = stringsPart is null ? [] : ReadPart(PartPath(stringsPart)).Elements(Main + "si").Select(Text).ToArray();
        var worksheet = ReadPart(PartPath(sheetPart));
        if (!inspect && worksheet.Element(Main + "mergeCells")?.Elements().Any(merge => {
                var last = ((string?)merge.Attribute("ref") ?? "").Split(':')[^1];
                return !int.TryParse(last.AsSpan(last.TakeWhile(char.IsAsciiLetterUpper).Count()), NumberStyles.None, Invariant, out var number) || number >= headerRow;
            }) == true)
            throw new InvalidDataException("Разъедините объединённые ячейки в строке заголовков и ниже.");
        var rows = new List<Row>();
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        Dictionary<string, string>? fields = null;
        int previousRow = 0;
        foreach (var row in worksheet.Element(Main + "sheetData")?.Elements(Main + "row") ?? [])
        {
            ct.ThrowIfCancellationRequested();
            if (!int.TryParse((string?)row.Attribute("r"), NumberStyles.None, Invariant, out var number) ||
                number <= previousRow || number > 1_048_576)
                throw new InvalidDataException("Некорректный номер строки листа «Расписание».");
            previousRow = number;
            if (number < headerRow) continue;
            if (inspect && number > headerRow) break;
            var cells = new Dictionary<string, Cell>(StringComparer.Ordinal);
            foreach (var node in row.Elements(Main + "c"))
            {
                var address = (string?)node.Attribute("r") ?? "";
                var column = new string(address.TakeWhile(char.IsAsciiLetterUpper).ToArray());
                if (column.Length is < 1 or > 3 || address != column + number.ToString(Invariant))
                    throw new InvalidDataException($"Строка {number}: некорректный адрес ячейки.");
                if (node.Element(Main + "f") is not null)
                    throw new InvalidDataException($"Строка {number}, ячейка {address}: замените формулу значением.");
                var value = (string?)node.Element(Main + "v") ?? "";
                var type = (string?)node.Attribute("t");
                var cell = type switch {
                    "inlineStr" => new Cell(Text(node.Element(Main + "is"))),
                    "s" when int.TryParse(value, NumberStyles.None, Invariant, out var index) && index < strings.Length => new(strings[index]),
                    "str" or "d" => new(value),
                    "b" when value is "0" or "1" => new(value, Boolean: true),
                    null or "n" => new(value, Numeric: true),
                    _ => throw new InvalidDataException($"Строка {number}, ячейка {address}: некорректное значение Excel.")
                };
                if (cell.Value.Length > 2000)
                    throw new InvalidDataException($"Строка {number}, ячейка {address}: значение длиннее 2000 символов.");
                if (!string.IsNullOrWhiteSpace(cell.Value) && !cells.TryAdd(column, cell))
                    throw new InvalidDataException($"Строка {number}: повтор ячейки {address}.");
            }
            if (cells.Count == 0) continue;
            if (cells.Count > 64) throw new InvalidDataException($"Строка {number}: допустимо не более 64 столбцов.");
            if (number == headerRow)
            {
                foreach (var (column, cell) in cells) headers.Add(column, cell.Value.Trim());
                if (inspect) break;
                fields = MapColumns(headers, options?.Mapping, headerRow, requiredTitles);
                continue;
            }
            if (fields is null) throw new InvalidDataException($"Строка {headerRow}: укажите заголовки таблицы.");
            if (rows.Count >= MaxRows) throw new InvalidDataException("Допустимо до 10 000 заполненных строк расписания.");
            if (options?.Mapping is null && cells.Keys.Any(column => !headers.ContainsKey(column)))
                throw new InvalidDataException($"Строка {number}: заполнен столбец без заголовка.");
            var mapped = cells.Where(cell => fields.ContainsKey(cell.Key))
                .ToDictionary(cell => fields[cell.Key], cell => cell.Value, StringComparer.OrdinalIgnoreCase);
            if (options?.Mapping is not null && mapped.Count == 0) continue;
            var original = cells.ToDictionary(cell =>
                options?.Mapping is null ? headers[cell.Key] : headers.TryGetValue(cell.Key, out var title) ? $"{cell.Key} · {title}" : cell.Key,
                cell => cell.Value);
            rows.Add(new(number, mapped, original));
        }
        if (!inspect && !allowEmptyRows && rows.Count == 0) throw new InvalidDataException("Добавьте хотя бы одну строку расписания после заголовков.");
        return new(sheets, name!, headerRow, headers, rows.ToArray(), date1904);
    }

    private static Dictionary<string, string> MapColumns(Dictionary<string, string> titles, Dictionary<string, string>? mapping, int headerRow, IReadOnlyCollection<string>? requiredTitles)
    {
        if (mapping is null)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var title in titles.Values)
                if (!seen.Add(title)) throw new InvalidDataException($"Строка {headerRow}: повтор заголовка «{title}».");
            var missing = (requiredTitles ?? Required).Except(seen, StringComparer.OrdinalIgnoreCase).ToArray();
            if (missing.Length > 0) throw new InvalidDataException($"Строка {headerRow}: отсутствуют столбцы {string.Join(", ", missing)}.");
            return titles;
        }
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var valid = Required.Concat(Optional).ToHashSet(StringComparer.Ordinal);
        if (mapping.Count > valid.Count) throw new InvalidDataException("Указано слишком много полей сопоставления.");
        foreach (var (field, column) in mapping)
            if (!valid.Contains(field) || column is null || !titles.ContainsKey(column) || !fields.TryAdd(column, field))
                throw new InvalidDataException("Проверьте сопоставление. Каждый столбец книги можно выбрать только для одного поля расписания.");
        var absent = Required.Except(mapping.Keys).ToArray();
        if (absent.Length > 0) throw new InvalidDataException($"Укажите столбцы для обязательных полей: {string.Join(", ", absent)}.");
        return fields;
    }

    internal static DateOnly? Date(Cell cell, bool date1904)
    {
        if (cell.Numeric && double.TryParse(cell.Value, NumberStyles.Float, Invariant, out var days) &&
            days is >= 1 and < 100_000 && days == Math.Truncate(days))
            return DateOnly.FromDateTime(DateTime.FromOADate(days + (date1904 ? 1462 : 0)));
        return DateOnly.TryParseExact(cell.Value.Trim(), ["yyyy-MM-dd", "dd.MM.yyyy", "d.M.yyyy"], Invariant, DateTimeStyles.None, out var date) ? date : null;
    }

    internal static TimeOnly? Time(Cell cell)
    {
        if (cell.Numeric && double.TryParse(cell.Value, NumberStyles.Float, Invariant, out var value) && value is >= 0 and < 1)
        {
            var minutes = value * 1440;
            var rounded = Math.Round(minutes);
            return Math.Abs(minutes - rounded) < 0.00001 && rounded < 1440 ? TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(rounded)) : null;
        }
        return TimeOnly.TryParseExact(cell.Value.Trim(), ["HH:mm", "H:mm"], Invariant, DateTimeStyles.None, out var time) ? time : null;
    }
}
