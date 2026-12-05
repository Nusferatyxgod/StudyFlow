
using Microsoft.AspNetCore.Identity;
using Npgsql;

sealed class ReleaseAccounts(NpgsqlDataSource source, PasswordHasher<string> hasher)
{
    internal static readonly (string Key, string Login, string Display, string Role, string? Subject)[] Defaults =
    [
        ("Admin", "admin", "Администратор", "admin", null),
        ("Student", "student", "Учебный студент 1", "student", null),
        ("Student2", "dgtu-student-2", "Учебный студент 2", "student", null),
        ("Student3", "dgtu-student-3", "Учебный студент 3", "student", null),
        ("Teacher1", "dgtu-teacher-1", "Учебный преподаватель 1", "teacher", "Моделирование информационных систем и технологий"),
        ("Teacher2", "dgtu-teacher-2", "Учебный преподаватель 2", "teacher", "Управление данными"),
        ("Teacher3", "dgtu-teacher-3", "Учебный преподаватель 3", "teacher", "Объектно-ориентированное программирование")
    ];

    public async Task SeedAsync(IConfiguration config)
    {
        const string group = "ВИС31";
        var entries = Defaults.Select(x => (Account: x, Password: config[$"Starter:{x.Key}Password"])).ToArray();
        if (entries.Any(x => x.Password is not { Length: >= 20 and <= 256 } || string.IsNullOrWhiteSpace(x.Password)) ||
            entries.Select(x => x.Password).Distinct(StringComparer.Ordinal).Count() != entries.Length)
            throw new InvalidOperationException("The seven release accounts require separate installation passwords (20–256 characters).");

        await using var connection = await source.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();
        foreach (var (account, password) in entries)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO users(login, display_name, password_hash, role)
                VALUES ($1,$2,$3,$4) ON CONFLICT(login) DO NOTHING RETURNING id
                """, connection, tx);
            insert.Parameters.AddWithValue(account.Login);
            insert.Parameters.AddWithValue(account.Display);
            insert.Parameters.AddWithValue(hasher.HashPassword(account.Login, password!));
            insert.Parameters.AddWithValue(account.Role);
            // Never change a pre-existing user's password, role, group or teaching assignments.
            if (await insert.ExecuteScalarAsync() is not int id) continue;

            if (account.Role == "student")
            {
                await using var preference = new NpgsqlCommand(
                    "INSERT INTO student_preferences(user_id, group_name) VALUES ($1,$2)", connection, tx);
                preference.Parameters.AddWithValue(id);
                preference.Parameters.AddWithValue(group);
                await preference.ExecuteNonQueryAsync();
            }
            else if (account.Subject is not null)
            {
                await using var marker = new NpgsqlCommand(
                    "INSERT INTO teaching_scope_overrides(teacher_id) VALUES ($1)", connection, tx);
                marker.Parameters.AddWithValue(id);
                await marker.ExecuteNonQueryAsync();
                await using var scope = new NpgsqlCommand(
                    "INSERT INTO teaching_scopes(teacher_id,group_name,subject) VALUES ($1,$2,$3)", connection, tx);
                scope.Parameters.AddWithValue(id);
                scope.Parameters.AddWithValue(group);
                scope.Parameters.AddWithValue(account.Subject);
                await scope.ExecuteNonQueryAsync();
            }
        }
        await tx.CommitAsync();
    }
}

