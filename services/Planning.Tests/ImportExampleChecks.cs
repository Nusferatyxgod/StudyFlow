using System.IO.Compression;

static class ImportExampleChecks
{
    public static void Validate(string examplesRoot)
    {
        using var archive = ZipFile.OpenRead(Path.Combine(examplesRoot, "schedule-json-example.zip"));
        var files = new Dictionary<string, byte[]>();
        foreach (var entry in archive.Entries)
        {
            const string parent = "schedule-json-example/";
            if (!entry.FullName.StartsWith(parent, StringComparison.Ordinal))
                throw new Exception("Учебный ZIP должен содержать папку schedule-json-example.");
            using var contents = entry.Open();
            using var bytes = new MemoryStream();
            contents.CopyTo(bytes);
            files.Add(entry.FullName[parent.Length..], bytes.ToArray());
        }
        var schedule = JsonDatasetImport.Parse(files);
        if (schedule.Lessons.Length != 1 || schedule.Groups.Length != 1)
            throw new Exception("Учебный снимок не разобран до одной вымышленной пары.");

        var catalogFiles = CatalogImportModel.Kinds.ToDictionary(
            kind => kind + ".json", kind => File.ReadAllBytes(Path.Combine(examplesRoot, "catalog", kind + ".json")));
        var catalog = CatalogImportModel.Build("synthetic-examples", catalogFiles,
            CatalogImportModel.Kinds.ToDictionary(kind => kind, _ => new List<CatalogEntry>()), [], []);
        if (catalog.Rows.Length != 5 || catalog.Rows.Any(row => row.Action != "create"))
            throw new Exception("Не все пять учебных справочников разобраны до корректных записей.");
        Console.WriteLine("Готовые файлы импорта проверены реальными парсерами: снимок с 1 парой и 5 справочников.");
    }
}
