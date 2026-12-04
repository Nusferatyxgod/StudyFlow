using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Npgsql;

sealed record TeachingScope(string Group, string Subject);

sealed class TeachingAccounts(IConfiguration config, NpgsqlDataSource source, PasswordHasher<string> hasher, ILogger<TeachingAccounts> logger)
{
    private IEnumerable<IConfigurationSection> Entries => config.GetSection("Teaching:Accounts").GetChildren();
    public bool Reserves(string login) => Entries.Any(entry => Login(entry) == login);
    public TeachingScope[] Scopes(string login) => Entries.SingleOrDefault(entry => Login(entry) == login)?
        .GetSection("Scopes").GetChildren()
        .Select(scope => new TeachingScope(scope["Group"]?.Trim() ?? "", scope["Subject"]?.Trim() ?? ""))
        .Where(scope => scope.Group is { Length: >= 1 and <= 150 } && scope.Subject is { Length: >= 1 and <= 80 } &&
            !scope.Group.Any(char.IsControl) && !scope.Subject.Any(char.IsControl))
        .Distinct().ToArray() ?? [];

    public async Task SeedAsync()
    {
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in Entries)
        {
            var login = Login(entry);
            var password = entry["Password"];
            var name = entry["DisplayName"]?.Trim() ?? "";
            if (!Regex.IsMatch(login, @"\A[a-z0-9][a-z0-9_.-]{2,31}\z", RegexOptions.CultureInvariant) ||
                login is "student" or "dispatcher" or "admin" || !unique.Add(login) ||
                password is not { Length: >= 12 and <= 256 } || string.IsNullOrWhiteSpace(password) ||
                name is not { Length: >= 1 and <= 80 } || name.Any(char.IsControl))
                throw new InvalidOperationException("Invalid or duplicate instructor account in Teaching:Accounts.");

            await using var cmd = source.CreateCommand("""
                INSERT INTO users(login,display_name,password_hash,role) VALUES ($1,$2,$3,'teacher')
                ON CONFLICT(login) DO NOTHING
                """);
            cmd.Parameters.AddWithValue(login);
            cmd.Parameters.AddWithValue(name);
            cmd.Parameters.AddWithValue(hasher.HashPassword(login, password));
            if (await cmd.ExecuteNonQueryAsync() == 0)
            {
                await using var existing = source.CreateCommand("SELECT role FROM users WHERE login=$1");
                existing.Parameters.AddWithValue(login);
                if ((string?)await existing.ExecuteScalarAsync() != "teacher")
                    logger.LogWarning("Instructor login {InstructorLogin} was not provisioned because it belongs to another role.", login);
            }
        }
    }

    private static string Login(IConfiguration entry) => entry["Login"]?.Trim().ToLowerInvariant() ?? "";
}
