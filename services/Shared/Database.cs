using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
namespace StudyFlow.Shared;
public static class Database
{
    public static void AddDatabase(this WebApplicationBuilder builder)
    {
        var connection = builder.Configuration.GetConnectionString("Database")
            ?? throw new InvalidOperationException("ConnectionStrings__Database is required.");
        builder.Services.AddSingleton(NpgsqlDataSource.Create(connection));
    }
    public static async Task MigrateAsync(this WebApplication app, Assembly assembly)
    {
        var source = app.Services.GetRequiredService<NpgsqlDataSource>();
        await using var connection = await source.OpenConnectionAsync();
        await using var tx = await connection.BeginTransactionAsync();
        // Serialise migration runners on this database, including multiple replicas.
        await using (var cmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(902103)", connection, tx))
            await cmd.ExecuteNonQueryAsync();
        await using (var cmd = new NpgsqlCommand("CREATE TABLE IF NOT EXISTS schema_migrations (name text PRIMARY KEY, checksum text NOT NULL, applied_at timestamptz NOT NULL DEFAULT now())", connection, tx))
            await cmd.ExecuteNonQueryAsync();
        foreach (var name in assembly.GetManifestResourceNames().Where(x => x.Contains(".Migrations.") && x.EndsWith(".sql")).Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            var sql = await reader.ReadToEndAsync();
            var checksum = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sql)));
            await using var read = new NpgsqlCommand("SELECT checksum FROM schema_migrations WHERE name=$1", connection, tx);
            read.Parameters.AddWithValue(name);
            var previous = await read.ExecuteScalarAsync();
            if (previous is string saved)
            {
                if (saved != checksum) throw new InvalidOperationException($"Applied migration changed: {name}");
                continue;
            }
            await using (var cmd = new NpgsqlCommand(sql, connection, tx)) await cmd.ExecuteNonQueryAsync();
            await using var insert = new NpgsqlCommand("INSERT INTO schema_migrations(name,checksum) VALUES ($1,$2)", connection, tx);
            insert.Parameters.AddWithValue(name); insert.Parameters.AddWithValue(checksum);
            await insert.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
    }
    public static void MapDatabaseHealth(this WebApplication app)
    {
        app.MapGet("/health/live", () => Results.Ok(new { status = "ok" }));
        app.MapGet("/health/ready", async Task<IResult> (NpgsqlDataSource source, CancellationToken ct) =>
        {
            try
            {
                await using var cmd = source.CreateCommand("SELECT 1");
                await cmd.ExecuteScalarAsync(ct);
                return Results.Ok(new { status = "ready" });
            }
            catch (NpgsqlException) { return Results.StatusCode(503); }
        });
    }
}
