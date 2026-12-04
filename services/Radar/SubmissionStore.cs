using Npgsql;

sealed record SubmissionInfo(string FileName, int SizeBytes, DateTime SubmittedAt);
sealed record TeacherSubmission(int Id, string StudentName, string FileName, int SizeBytes, DateTime SubmittedAt);
sealed record StoredFile(string FileName, byte[] Content);

sealed class SubmissionStore(NpgsqlDataSource source)
{
    public const int MaxBytes = 50 * 1024 * 1024;
    public const int MaxRequestBytes = MaxBytes + 1024 * 1024;
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".docx", ".txt", ".png", ".jpg", ".jpeg", ".zip", ".cpp", ".c", ".hpp", ".h",
        ".cs", ".py", ".md", ".odt", ".xlsx", ".csv", ".pptx"
    };

    public static bool ValidName(string name) =>
        name.Length is > 0 and <= 160 && name == name.Trim() && !name.StartsWith('.') &&
        !name.Any(ch => char.IsControl(ch) || char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format ||
            ch is '/' or '\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*') &&
        AllowedExtensions.Contains(Path.GetExtension(name));

    public async Task<string?> Mode(string group, int id, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("SELECT submission_mode FROM radar_assignments WHERE id=$1 AND group_name=$2");
        cmd.Parameters.AddWithValue(id); cmd.Parameters.AddWithValue(group);
        return (string?)await cmd.ExecuteScalarAsync(ct);
    }

    public async Task<SubmissionInfo?> Save(string group, RadarUser user, int id, string name, byte[] data, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("""
            INSERT INTO radar_assignment_submissions(assignment_id,student_id,student_login,student_name,file_name,file_data)
            SELECT id,$3,$4,$5,$6,$7 FROM radar_assignments
                WHERE id=$1 AND group_name=$2 AND submission_mode='file' FOR KEY SHARE
            ON CONFLICT (assignment_id,student_id,student_login) DO UPDATE SET
                student_name=excluded.student_name,file_name=excluded.file_name,file_data=excluded.file_data,submitted_at=clock_timestamp()
            RETURNING file_name,octet_length(file_data),submitted_at
            """);
        cmd.Parameters.AddWithValue(id); cmd.Parameters.AddWithValue(group); cmd.Parameters.AddWithValue(user.Id);
        cmd.Parameters.AddWithValue(user.Login); cmd.Parameters.AddWithValue(user.DisplayName);
        cmd.Parameters.AddWithValue(name); cmd.Parameters.AddWithValue(data);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new(r.GetString(0),r.GetInt32(1),r.GetDateTime(2)) : null;
    }

    public async Task<StoredFile?> StudentFile(string group, RadarUser user, int id, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("""
            SELECT s.file_name,s.file_data FROM radar_assignment_submissions s
            JOIN radar_assignments a ON a.id=s.assignment_id AND a.submission_mode='file'
            WHERE a.id=$1 AND a.group_name=$2 AND s.student_id=$3 AND s.student_login=$4
            """);
        cmd.Parameters.AddWithValue(id); cmd.Parameters.AddWithValue(group);
        cmd.Parameters.AddWithValue(user.Id); cmd.Parameters.AddWithValue(user.Login);
        return await File(cmd,ct);
    }

    public async Task<List<TeacherSubmission>?> ForTeacher(RadarUser user, int assignment, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("""
            SELECT s.id,s.student_name,s.file_name,octet_length(s.file_data),s.submitted_at
            FROM radar_assignments a LEFT JOIN radar_assignment_submissions s ON s.assignment_id=a.id
            WHERE a.id=$1 AND a.teacher_id=$2 AND a.teacher_login=$3 ORDER BY s.submitted_at DESC,s.id
            """);
        cmd.Parameters.AddWithValue(assignment); cmd.Parameters.AddWithValue(user.Id); cmd.Parameters.AddWithValue(user.Login);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        var list = new List<TeacherSubmission>();
        do
        {
            if (!r.IsDBNull(0)) list.Add(new(r.GetInt32(0),r.GetString(1),r.GetString(2),r.GetInt32(3),r.GetDateTime(4)));
        } while (await r.ReadAsync(ct));
        return list;
    }

    public async Task<StoredFile?> TeacherFile(RadarUser user, int assignment, int submission, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("""
            SELECT s.file_name,s.file_data FROM radar_assignment_submissions s JOIN radar_assignments a ON a.id=s.assignment_id
            WHERE a.id=$1 AND a.teacher_id=$2 AND a.teacher_login=$3 AND s.id=$4
            """);
        cmd.Parameters.AddWithValue(assignment); cmd.Parameters.AddWithValue(user.Id);
        cmd.Parameters.AddWithValue(user.Login); cmd.Parameters.AddWithValue(submission);
        return await File(cmd,ct);
    }

    private static async Task<StoredFile?> File(NpgsqlCommand cmd, CancellationToken ct)
    {
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new(r.GetString(0),r.GetFieldValue<byte[]>(1)) : null;
    }
}
