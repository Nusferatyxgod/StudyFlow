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
    internal record Row(int Number, Dictionary<string, Cell> Cells);

    internal static (Row[] Rows, bool Date1904) Read(byte[] file, CancellationToken ct)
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
        var sheet = book.Element(Main + "sheets")?.Elements(Main + "sheet")
            .SingleOrDefault(row => string.Equals((string?)row.Attribute("name"), "Расписание", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("В книге нужен лист «Расписание».");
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
        if (sheet.Attribute("state") is { Value: not "visible" }) throw new InvalidDataException("Сделайте лист «Расписание» видимым.");
        var stringsPart = relations.SingleOrDefault(rel => (string?)rel.Attribute("Type") == Relationships.NamespaceName + "/sharedStrings");
        string Text(XElement? node) => node is null ? "" : string.Concat(node.Elements(Main + "t").Concat(
            node.Elements(Main + "r").SelectMany(run => run.Elements(Main + "t"))).Select(value => value.Value));
        var strings = stringsPart is null ? [] : ReadPart(PartPath(stringsPart)).Elements(Main + "si").Select(Text).ToArray();
        var worksheet = ReadPart(PartPath(sheetPart));
        if (worksheet.Element(Main + "mergeCells")?.Elements().Any() == true)
            throw new InvalidDataException("На листе «Расписание» разъедините объединённые ячейки.");
        var rows = new List<Row>();
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        int previousRow = 0;
        foreach (var row in worksheet.Element(Main + "sheetData")?.Elements(Main + "row") ?? [])
        {
            ct.ThrowIfCancellationRequested();
            if (!int.TryParse((string?)row.Attribute("r"), NumberStyles.None, Invariant, out var number) ||
                number <= previousRow || number > 1_048_576)
                throw new InvalidDataException("Некорректный номер строки листа «Расписание».");
            previousRow = number;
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
            if (number == 1)
            {
                var titles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (column, cell) in cells)
                {
                    var heading = cell.Value.Trim();
                    if (!titles.Add(heading)) throw new InvalidDataException($"Строка 1: повтор заголовка «{heading}».");
                    headers.Add(column, heading);
                }
                if (new[] { "Дата", "Начало", "Конец", "Группа", "Дисциплина" }.Except(titles, StringComparer.OrdinalIgnoreCase).ToArray() is { Length: > 0 } missing)
                    throw new InvalidDataException($"Строка 1: отсутствуют столбцы {string.Join(", ", missing)}.");
                continue;
            }
            if (headers.Count == 0) throw new InvalidDataException("Укажите заголовки таблицы в первой строке листа.");
            if (rows.Count >= MaxRows) throw new InvalidDataException("Допустимо до 10 000 заполненных строк расписания.");
            if (cells.Keys.Any(column => !headers.ContainsKey(column)))
                throw new InvalidDataException($"Строка {number}: заполнен столбец без заголовка.");
            rows.Add(new(number, cells.ToDictionary(cell => headers[cell.Key], cell => cell.Value, StringComparer.OrdinalIgnoreCase)));
        }
        if (rows.Count == 0) throw new InvalidDataException("Добавьте хотя бы одну строку расписания после заголовков.");
        return (rows.ToArray(), (string?)book.Element(Main + "workbookPr")?.Attribute("date1904") is "1" or "true");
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
