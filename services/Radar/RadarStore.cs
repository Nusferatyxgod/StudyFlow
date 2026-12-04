using System.Globalization;
using Npgsql;

sealed record RadarTask(int Id, string Title, string Subject, DateOnly DueDate, bool Completed);
sealed record RadarDraft(string Title, string Subject, DateOnly DueDate);

sealed class RadarStore(NpgsqlDataSource source)
{
    internal const int Limit = 300;
    private const int AccountLockNamespace = 98961729;
    private const string TaskColumns = "id,title,subject,due_date,completed";

    public static RadarDraft? Validate(string? title, string? subject, string? dueDate, out string? error)
    {
        title = title?.Trim();
        subject = subject?.Trim() ?? "";
        if (string.IsNullOrEmpty(title) || title.Length > 120 || title.Any(char.IsControl))
            error = "Введите название задачи до 120 символов.";
        else if (subject.Length > 80 || subject.Any(char.IsControl))
            error = "Название предмета должно быть не длиннее 80 символов.";
        else if (!DateOnly.TryParseExact(dueDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
                 date.Year is < 2000 or > 2100)
            error = "Выберите корректный срок с 2000 по 2100 год.";
        else
        {
            error = null;
            return new RadarDraft(title, subject, date);
        }
        return null;
    }

    public async Task<IReadOnlyList<RadarTask>> ListAsync(int owner, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand($"SELECT {TaskColumns} FROM radar_tasks WHERE owner_id=$1 ORDER BY completed,due_date,id");
        cmd.Parameters.AddWithValue(owner);
        var tasks = new List<RadarTask>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) tasks.Add(Read(reader));
        return tasks;
    }

    public async Task<RadarTask?> CreateAsync(int owner, RadarDraft draft, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // Лимит действует и при одновременных запросах одного студента.
        await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock($1,$2)", connection, tx))
        {
            gate.Parameters.AddWithValue(AccountLockNamespace);
            gate.Parameters.AddWithValue(owner);
            await gate.ExecuteNonQueryAsync(ct);
        }
        await using var cmd = new NpgsqlCommand($"""
            INSERT INTO radar_tasks(owner_id,title,subject,due_date)
            SELECT $1,$2,$3,$4 WHERE (SELECT count(*) FROM radar_tasks WHERE owner_id=$1) < $5
            RETURNING {TaskColumns}
            """, connection, tx);
        AddDraft(cmd, owner, draft);
        cmd.Parameters.AddWithValue(Limit);
        var task = await ReadOneAsync(cmd, ct);
        await tx.CommitAsync(ct);
        return task;
    }

    public async Task<RadarTask?> UpdateAsync(int owner, int id, RadarDraft draft, bool completed, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand($"""
            UPDATE radar_tasks SET title=$2,subject=$3,due_date=$4,completed=$5
            WHERE owner_id=$1 AND id=$6
            RETURNING {TaskColumns}
            """);
        AddDraft(cmd, owner, draft);
        cmd.Parameters.AddWithValue(completed);
        cmd.Parameters.AddWithValue(id);
        return await ReadOneAsync(cmd, ct);
    }

    public async Task<bool> DeleteAsync(int owner, int id, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("DELETE FROM radar_tasks WHERE owner_id=$1 AND id=$2");
        cmd.Parameters.AddWithValue(owner);
        cmd.Parameters.AddWithValue(id);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    private static void AddDraft(NpgsqlCommand cmd, int owner, RadarDraft draft)
    {
        cmd.Parameters.AddWithValue(owner);
        cmd.Parameters.AddWithValue(draft.Title);
        cmd.Parameters.AddWithValue(draft.Subject);
        cmd.Parameters.AddWithValue(draft.DueDate);
    }

    private static RadarTask Read(NpgsqlDataReader reader) =>
        new(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetFieldValue<DateOnly>(3), reader.GetBoolean(4));

    private static async Task<RadarTask?> ReadOneAsync(NpgsqlCommand cmd, CancellationToken ct)
    {
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }
}
