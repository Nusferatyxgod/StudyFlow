using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Npgsql;

sealed record TeacherSummary(int Id, string Login, string DisplayName, TeachingScope[] Scopes);
sealed record CreateTeacherInput(string? Login, string? DisplayName, string? Password, TeachingScope?[]? Scopes);
sealed record PutTeacherScopes(TeachingScope?[]? Scopes);

sealed class ManagedTeaching(NpgsqlDataSource source, PasswordHasher<string> hasher, TeachingAccounts config)
{
    public static bool IsLogin(string? raw, out string login)
    {
        login = raw?.Trim().ToLowerInvariant() ?? "";
        return Regex.IsMatch(login, @"\A[a-z0-9][a-z0-9_.-]{2,31}\z", RegexOptions.CultureInvariant) &&
               login is not ("admin" or "student" or "dispatcher");
    }

    public static TeachingScope[]? Validate(TeachingScope?[]? scopes)
    {
        if (scopes is null || scopes.Length > 100) return null;
        var normalized = new List<TeachingScope>();
        foreach (var row in scopes)
        {
            var group = row?.Group?.Trim();
            var subject = row?.Subject?.Trim();
            if (group is not { Length: >= 1 and <= 150 } || subject is not { Length: >= 1 and <= 80 } ||
                group.Any(char.IsControl) || subject.Any(char.IsControl)) return null;
            normalized.Add(new(group, subject));
        }
        return normalized.Distinct().OrderBy(x => x.Group).ThenBy(x => x.Subject).ToArray();
    }

    public async Task<TeachingScope[]> Scopes(SessionUser teacher, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("""
            SELECT s.group_name,s.subject FROM teaching_scope_overrides o LEFT JOIN teaching_scopes s USING (teacher_id)
            WHERE o.teacher_id=$1 ORDER BY s.group_name,s.subject
            """);
        cmd.Parameters.AddWithValue(teacher.Id);
        await using var r=await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return config.Scopes(teacher.Login);
        var scopes = new List<TeachingScope>();
        do { if (!r.IsDBNull(0)) scopes.Add(new(r.GetString(0), r.GetString(1))); } while (await r.ReadAsync(ct));
        return scopes.ToArray();
    }

    public async Task<List<TeacherSummary>> List(CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("""
            SELECT t.id,t.login,t.display_name,o.teacher_id,s.group_name,s.subject
            FROM users t LEFT JOIN teaching_scope_overrides o ON o.teacher_id=t.id
            LEFT JOIN teaching_scopes s ON s.teacher_id=o.teacher_id
            WHERE t.role='teacher' ORDER BY t.login,t.id,s.group_name,s.subject
            """);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var byTeacher = new Dictionary<int, (string Login, string Name, bool Managed, List<TeachingScope> Scopes)>();
        while (await r.ReadAsync(ct))
        {
            var id = r.GetInt32(0);
            if (!byTeacher.TryGetValue(id, out var teacher))
                byTeacher[id] = teacher = (r.GetString(1),r.GetString(2),!r.IsDBNull(3),[]);
            if (!r.IsDBNull(4)) teacher.Scopes.Add(new(r.GetString(4),r.GetString(5)));
        }
        return byTeacher.Select(x => new TeacherSummary(x.Key,x.Value.Login,x.Value.Name,
            x.Value.Managed ? x.Value.Scopes.ToArray() : config.Scopes(x.Value.Login))).ToList();
    }

    public async Task<TeacherSummary?> Create(string login,string name,string password, TeachingScope[] scopes, CancellationToken ct)
    {
        var hash=hasher.HashPassword(login,password);
        await using var conn=await source.OpenConnectionAsync(ct);
        await using var tx=await conn.BeginTransactionAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO users(login,display_name,password_hash,role) VALUES($1,$2,$3,'teacher')
            ON CONFLICT(login) DO NOTHING RETURNING id
            """,conn,tx);
        cmd.Parameters.AddWithValue(login);cmd.Parameters.AddWithValue(name);cmd.Parameters.AddWithValue(hash);
        if (await cmd.ExecuteScalarAsync(ct) is not int id) return null;
        await Replace(conn,tx,id,scopes,ct);
        await tx.CommitAsync(ct);
        return new(id,login,name,scopes);
    }

    public async Task<bool> Update(int id, TeachingScope[] scopes, CancellationToken ct)
    {
        await using var conn=await source.OpenConnectionAsync(ct);
        await using var tx=await conn.BeginTransactionAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT id FROM users WHERE id=$1 AND role='teacher' FOR UPDATE",conn,tx);
        cmd.Parameters.AddWithValue(id);
        if (await cmd.ExecuteScalarAsync(ct) is null) return false;
        await Replace(conn,tx,id,scopes,ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private static async Task Replace(NpgsqlConnection conn,NpgsqlTransaction tx,int id,TeachingScope[] scopes,CancellationToken ct)
    {
        await using (var marker=new NpgsqlCommand("INSERT INTO teaching_scope_overrides VALUES ($1) ON CONFLICT DO NOTHING",conn,tx))
        {
            marker.Parameters.AddWithValue(id); await marker.ExecuteNonQueryAsync(ct);
        }
        await using (var clear=new NpgsqlCommand("DELETE FROM teaching_scopes WHERE teacher_id=$1",conn,tx))
        {
            clear.Parameters.AddWithValue(id); await clear.ExecuteNonQueryAsync(ct);
        }
        if (scopes.Length == 0) return;
        await using var add=new NpgsqlCommand("""
            INSERT INTO teaching_scopes(teacher_id,group_name,subject)
            SELECT $1,d.group_name,d.subject FROM unnest($2,$3) AS d(group_name,subject)
            """,conn,tx);
        add.Parameters.AddWithValue(id);
        add.Parameters.AddWithValue(scopes.Select(s=>s.Group).ToArray());
        add.Parameters.AddWithValue(scopes.Select(s=>s.Subject).ToArray());
        await add.ExecuteNonQueryAsync(ct);
    }
}
