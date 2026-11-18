using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Npgsql;
using NpgsqlTypes;

static class CalculationJobChecks
{
    private static PreparedCalculation Fixture()
    {
        var day = new DateOnly(2036, 9, 1);
        var work = new WorkloadItem(1, 3, new("Практика", 1, [new(1, 0)], [1], day, day.AddDays(1), 2, 90, [], 2));
        return new(new(1, [1], SpreadAcrossDays: true, PreferEarlier: true), new(1, 2, new("Тест", day, day.AddDays(1), [], [])), [work],
            new() {
                ["subjects"] = [new(1, "Предмет", null, null, [], [])], ["groups"] = [new(1, "Группа", null, 20, [], [])],
                ["teachers"] = [new(1, "Преподаватель", null, null, [], [1])], ["rooms"] = [new(1, "Аудитория", 30, null, [], [])], ["equipment"] = []
            }, new() { [1] = 1 }, [new(1, day)], [new(1, WorkloadCalculation.WeekStart(day), 1)],
            [new(day, new(9, 0), new(10, 30)), new(day.AddDays(1), new(9, 0), new(10, 30))], [], []);
    }
    public static void Pure()
    {
        var input = JsonSerializer.Deserialize<PreparedCalculation>(JsonSerializer.Serialize(Fixture(), CalculationJobs.Json), CalculationJobs.Json)!;
        CalculationCheckpoint? saved = null;
        using var cancel = new CancellationTokenSource();
        try {
            WorkloadCalculation.Calculate(input, Guid.NewGuid(), cancel.Token, checkpoint: value => { saved = value; cancel.Cancel(); });
            throw new Exception("Отмена после контрольной точки проигнорирована");
        } catch (OperationCanceledException) { }
        Check(saved is not null && saved.Lessons.Length == 1, "Не сохранён вариант перед отменой");
        var resumed = WorkloadCalculation.Calculate(input, Guid.NewGuid(), CancellationToken.None, resume: saved);
        Check(resumed.Snapshot.Placed.Length == 1 && resumed.Snapshot.Unplaced.Length == 0, "После восстановления потерян недельный остаток");
        Check(resumed.Snapshot.Placed[0].Date == input.Calendar.Input.To, "Потерян учёт ранее назначенных дней");
        Check(resumed.Snapshot.CalendarVersion == 2 && resumed.Snapshot.WorkloadVersions[0].Version == 3 && resumed.Snapshot.AssignedCounts![1] == 1, "Потеряны версии снимка");
        // Сохранённый улучшенный вариант должен пережить следующий последовательный проход.
        CalculationCheckpoint? first = null;
        WorkloadCalculation.Calculate(input, Guid.NewGuid(), CancellationToken.None, resume: new(resumed.Snapshot.Placed, []), checkpoint: x => first ??= x);
        Check(first!.Lessons[0].Date == input.Calendar.Input.To, "Возобновление ухудшило контрольную точку");
        Console.WriteLine("Фоновые расчёты: сериализация снимка, отмена и продолжение с учётом назначенных дней/недель проверены.");
    }

    public static async Task Store(string connectionString)
    {
        // Отдельная случайная схема: тест не меняет данные приложения.
        var schema = "jobs_test_" + Guid.NewGuid().ToString("N");
        await using var admin = NpgsqlDataSource.Create(connectionString);
        await using (var create = admin.CreateCommand($"CREATE SCHEMA {schema}")) await create.ExecuteNonQueryAsync();
        try
        {
            var settings = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = schema };
            await using var source = NpgsqlDataSource.Create(settings.ConnectionString);
            foreach (var migration in new[] { "008_generated_drafts.sql", "012_calculation_jobs.sql" })
            {
                var assembly = typeof(WorkloadCalculation).Assembly;
                using var stream = assembly.GetManifestResourceStream(assembly.GetManifestResourceNames().Single(n => n.EndsWith(migration)))!;
                using var reader = new StreamReader(stream);
                await using var cmd = source.CreateCommand(await reader.ReadToEndAsync());
                await cmd.ExecuteNonQueryAsync();
            }
            var jobs = new CalculationJobs(source, null!);
            async Task<Guid> Enqueue()
            {
                var id = Guid.NewGuid();
                await using var cmd = source.CreateCommand("INSERT INTO calculation_jobs(id,status,input,solver_seconds,total) VALUES($1,'queued',$2,5,1)");
                cmd.Parameters.AddWithValue(id); cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(Fixture(), CalculationJobs.Json));
                await cmd.ExecuteNonQueryAsync(); return id;
            }
            async Task Expire(Guid id)
            {
                await using var cmd = source.CreateCommand("UPDATE calculation_jobs SET lease_until=clock_timestamp()-interval '1 second' WHERE id=$1");
                cmd.Parameters.AddWithValue(id); await cmd.ExecuteNonQueryAsync();
            }
            async Task<string> State(Guid id)
            {
                await using var cmd = source.CreateCommand("SELECT status FROM calculation_jobs WHERE id=$1"); cmd.Parameters.AddWithValue(id);
                return (string)(await cmd.ExecuteScalarAsync())!;
            }
            var ct = CancellationToken.None;
            var id = await Enqueue();
            var claims = await Task.WhenAll(jobs.Claim(ct), jobs.Claim(ct));
            Check(claims.Count(x => x is not null) == 1, "Два исполнителя захватили одну задачу");
            var old = claims.Single(x => x is not null)!;
            var computed = WorkloadCalculation.Calculate(old.Input, Guid.NewGuid(), ct);
            var checkpoint = new CalculationCheckpoint(computed.Snapshot.Placed, computed.Snapshot.Warnings);
            Check(await jobs.Pulse(old, checkpoint, "solver_solve", 100, ct) == "running", "Не сохранена контрольная точка");
            await Expire(id);
            Check(await jobs.Pulse(old, checkpoint, "late", 100, ct) is null, "Просроченная аренда ожила");
            var recovered = (await jobs.Claim(ct))!;
            Check(recovered.Token != old.Token && recovered.Checkpoint!.Lessons.Length == 1, "Не восстановлена контрольная точка после падения");
            await jobs.Finish(old, checkpoint, computed, "completed", 100, ct);
            Check(await State(id) == "running", "Старый исполнитель завершил чужую задачу");
            await jobs.Finish(recovered, checkpoint, computed, "completed", 20, ct);
            await jobs.Finish(recovered, checkpoint, computed, "completed", 20, ct);
            await using (var count = source.CreateCommand("SELECT count(*) FROM workload_calculations")) Check((long)(await count.ExecuteScalarAsync())! == 1, "Повторное завершение создало дубликат");
            Check(await State(id) == "completed", "Нет итогового состояния");
            Check(((IStatusCodeHttpResult)await jobs.ChangeState(id, true, ct)).StatusCode == 409, "Полный итог ошибочно поставлен на продолжение");
            // Частичный итог можно продолжить, сохранив checkpoint и неизменяемый снимок.
            await using (var partial = source.CreateCommand("UPDATE calculation_jobs SET total=2 WHERE id=$1"))
            { partial.Parameters.AddWithValue(id); await partial.ExecuteNonQueryAsync(); }
            Check(((IStatusCodeHttpResult)await jobs.ChangeState(id, true, ct)).StatusCode == 200, "Частичный итог нельзя продолжить");
            var continuing = (await jobs.Claim(ct))!;
            Check(continuing.Checkpoint!.Lessons.Length == 1, "Продолжение частичного итога потеряло checkpoint");
            await jobs.Finish(continuing, checkpoint, null, "paused", 1, ct);


            id = await Enqueue();
            Check(((IStatusCodeHttpResult)await jobs.ChangeState(id, false, ct)).StatusCode == 200, "Не остановлена очередь");
            Check(await jobs.Claim(ct) is null, "Остановленная задача запустилась");
            await jobs.ChangeState(id, true, ct);
            var running = (await jobs.Claim(ct))!;
            await jobs.ChangeState(id, false, ct);
            Check(await jobs.Pulse(running, checkpoint, "solver_solve", 12, ct) == "pausing", "Исполнитель не увидел остановку");
            await jobs.Finish(running, checkpoint, computed, "completed", 3, ct);
            Check(await State(id) == "paused", "Гонка завершения проигнорировала остановку");
            await jobs.ChangeState(id, true, ct);
            running = (await jobs.Claim(ct))!;
            Check(running.Checkpoint!.Lessons.Length == 1, "Продолжение потеряло вариант");
            await jobs.ChangeState(id, false, ct);
            await Expire(id);
            Check(await jobs.Claim(ct) is null && await State(id) == "paused", "Перезапуск отменил запрос остановки");
            await jobs.ChangeState(id, true, ct);
            running = (await jobs.Claim(ct))!;
            await jobs.Finish(running, checkpoint, null, "failed", 1, ct);
            await jobs.ChangeState(id, true, ct);
            Check(await State(id) == "queued", "Ошибка не допускает повторной попытки");
            Console.WriteLine("PostgreSQL: конкурентный захват, восстановление, fencing, остановка/продолжение, гонка завершения и отсутствие дубликатов проверены.");
        }
        finally { await using var drop = admin.CreateCommand($"DROP SCHEMA {schema} CASCADE"); await drop.ExecuteNonQueryAsync(); }
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}
