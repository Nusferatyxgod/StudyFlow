using Npgsql;

sealed record Assignment(int Id, string Group, string Subject, string Title, string Instructions, DateOnly DueDate,
    int EstimatedMinutes, string TeacherName, string SubmissionMode, bool Completed = false, SubmissionInfo? Submission = null);
sealed record AssignmentInput(string? Group, string? Subject, string? Title, string? Instructions, string? DueDate,
    int EstimatedMinutes, string? SubmissionMode);
sealed record LoadInput(string? Group, string? Subject, string? DueDate, int EstimatedMinutes);
sealed record TeachingScope(string Group, string Subject);
sealed record SelectedGroup(string? Group);

sealed class AssignmentStore(NpgsqlDataSource source)
{
    private const string Columns = "id,group_name,subject,title,instructions,due_date,estimated_minutes,teacher_name,submission_mode";
    public async Task<List<Assignment>> ForGroup(string group, RadarUser user, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("""
            SELECT a.id,a.group_name,a.subject,a.title,a.instructions,a.due_date,a.estimated_minutes,a.teacher_name,a.submission_mode,
                   p.assignment_id IS NOT NULL,s.file_name,octet_length(s.file_data),s.submitted_at
            FROM radar_assignments a
            LEFT JOIN radar_assignment_progress p
                ON p.assignment_id=a.id AND p.student_id=$2 AND p.student_login=$3
            LEFT JOIN radar_assignment_submissions s
                ON s.assignment_id=a.id AND s.student_id=$2 AND s.student_login=$3
            WHERE a.group_name=$1 ORDER BY a.due_date,a.id
            """);
        cmd.Parameters.AddWithValue(group); cmd.Parameters.AddWithValue(user.Id); cmd.Parameters.AddWithValue(user.Login);
        return await Read(cmd, ct);
    }
    public async Task<bool> SetProgress(string group, RadarUser user, int id, bool completed, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand(completed ? """
            WITH allowed AS (SELECT id FROM radar_assignments WHERE id=$1 AND group_name=$2 FOR KEY SHARE),
            updated AS (
                INSERT INTO radar_assignment_progress(assignment_id,student_id,student_login)
                SELECT id,$3,$4 FROM allowed ON CONFLICT DO NOTHING
            )
            SELECT EXISTS (SELECT 1 FROM allowed)
            """ : """
            WITH allowed AS (SELECT id FROM radar_assignments WHERE id=$1 AND group_name=$2 FOR KEY SHARE),
            updated AS (
                DELETE FROM radar_assignment_progress
                WHERE assignment_id IN (SELECT id FROM allowed) AND student_id=$3 AND student_login=$4
            )
            SELECT EXISTS (SELECT 1 FROM allowed)
            """);
        cmd.Parameters.AddWithValue(id); cmd.Parameters.AddWithValue(group);
        cmd.Parameters.AddWithValue(user.Id); cmd.Parameters.AddWithValue(user.Login);
        return await cmd.ExecuteScalarAsync(ct) is true;
    }
    public async Task<List<Assignment>> ForTeacher(RadarUser user, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand($"SELECT {Columns} FROM radar_assignments WHERE teacher_id=$1 AND teacher_login=$2 ORDER BY due_date DESC,id DESC LIMIT 300");
        cmd.Parameters.AddWithValue(user.Id); cmd.Parameters.AddWithValue(user.Login);
        return await Read(cmd, ct);
    }
    public async Task<Assignment?> Create(RadarUser user, TeachingScope scope, AssignmentInput input, DateOnly due, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(98961730,$1)", connection, tx))
        {
            gate.Parameters.AddWithValue(user.Id);
            await gate.ExecuteNonQueryAsync(ct);
        }
        await using var cmd = new NpgsqlCommand($"""
            INSERT INTO radar_assignments(teacher_id,teacher_login,teacher_name,group_name,subject,title,instructions,due_date,estimated_minutes,submission_mode)
            SELECT $1,$2,$3,$4,$5,$6,$7,$8,$9,$10
            WHERE (SELECT count(*) FROM radar_assignments WHERE teacher_id=$1 AND teacher_login=$2) < 300
            RETURNING {Columns}
            """, connection, tx);
        cmd.Parameters.AddWithValue(user.Id); cmd.Parameters.AddWithValue(user.Login); cmd.Parameters.AddWithValue(user.DisplayName);
        cmd.Parameters.AddWithValue(scope.Group); cmd.Parameters.AddWithValue(scope.Subject);
        cmd.Parameters.AddWithValue(input.Title!.Trim()); cmd.Parameters.AddWithValue(input.Instructions?.Trim() ?? "");
        cmd.Parameters.AddWithValue(due); cmd.Parameters.AddWithValue(input.EstimatedMinutes);
        cmd.Parameters.AddWithValue(input.SubmissionMode ?? "in_person");
        var saved = (await Read(cmd, ct)).SingleOrDefault();
        await tx.CommitAsync(ct);
        return saved;
    }
    public async Task<bool> Withdraw(RadarUser user, int id, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("DELETE FROM radar_assignments WHERE teacher_id=$1 AND teacher_login=$2 AND id=$3");
        cmd.Parameters.AddWithValue(user.Id); cmd.Parameters.AddWithValue(user.Login); cmd.Parameters.AddWithValue(id);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }
    public async Task<List<WorkloadDayInput>> Days(string group, DateOnly due, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("""
            SELECT due_date, count(*)::integer, sum(estimated_minutes) FROM radar_assignments
            WHERE group_name = $1 AND due_date BETWEEN $2 AND $3 GROUP BY due_date
            """);
        cmd.Parameters.AddWithValue(group); cmd.Parameters.AddWithValue(due.AddDays(-3)); cmd.Parameters.AddWithValue(due.AddDays(3));
        var days = new List<WorkloadDayInput>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) days.Add(new(reader.GetFieldValue<DateOnly>(0),reader.GetInt32(1),reader.GetInt64(2)));
        return days;
    }
    private static async Task<List<Assignment>> Read(NpgsqlCommand cmd, CancellationToken ct)
    {
        var list = new List<Assignment>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) list.Add(new(reader.GetInt32(0),reader.GetString(1),reader.GetString(2),reader.GetString(3),
            reader.GetString(4),reader.GetFieldValue<DateOnly>(5),reader.GetInt32(6),reader.GetString(7),reader.GetString(8),reader.FieldCount > 9 && reader.GetBoolean(9),
            reader.FieldCount > 10 && !reader.IsDBNull(10) ? new(reader.GetString(10),reader.GetInt32(11),reader.GetDateTime(12)) : null));
        return list;
    }
}
