using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

record CalculationJobInput(WorkloadCalculationInput Calculation, int SolverSeconds = 60);
record ClaimedCalculation(Guid Id, Guid Token, PreparedCalculation Input, int SolverSeconds, CalculationCheckpoint? Checkpoint);

sealed class CalculationJobs(NpgsqlDataSource source, WorkloadCalculation calculation)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public async Task<IResult> Create(CalculationJobInput request, HttpContext http, CancellationToken ct, Guid? baselineCalculationId = null)
    {
        if (request.Calculation is null || request.SolverSeconds is < 5 or > 1800)
            return Results.BadRequest(new { message = "Укажите расчёт и предел работы решателя от 5 до 1800 секунд." });
        var (input, error) = await calculation.Capture(request.Calculation, http, ct, large: true);
        if (error is not null) return error;
        var id = Guid.NewGuid();
        await using var cmd = source.CreateCommand("""
            INSERT INTO calculation_jobs(id,status,input,solver_seconds,total,baseline_calculation_id) VALUES ($1,'queued',$2,$3,$4,$5)
            """);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(input, Json));
        cmd.Parameters.AddWithValue(request.SolverSeconds);
        cmd.Parameters.AddWithValue(input!.Workloads.Sum(w => w.Input.LessonCount - input.Assigned.GetValueOrDefault(w.Id)));
        cmd.Parameters.AddWithValue(NpgsqlDbType.Uuid, (object?)baselineCalculationId ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
        return Results.Accepted($"/api/planning/calculation-jobs/{id}", new { id });
    }

    public async Task<IResult> Rerun(Guid id, Guid? expectedCalculationId, HttpContext http, CancellationToken ct)
    {
        CalculationJobInput request;
        Guid baseline;
        await using (var cmd = source.CreateCommand("""
            SELECT (input->'request')::text,solver_seconds,calculation_id FROM calculation_jobs WHERE id=$1 AND status='completed'
            """))
        {
            cmd.Parameters.AddWithValue(id);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
                return Results.NotFound(new { message = "Завершённая задача не найдена. Обновите список фоновых расчётов." });
            if (reader.IsDBNull(0) || JsonSerializer.Deserialize<WorkloadCalculationInput>(reader.GetString(0), Json) is not { } calculationRequest)
                return Results.Conflict(new { message = "В исходной задаче отсутствуют параметры расчёта." });
            if (reader.IsDBNull(2))
                return Results.Conflict(new { message = "Исходный результат отсутствует." });
            baseline = reader.GetGuid(2);
            if (expectedCalculationId is { } expected && expected != baseline)
                return Results.Conflict(new { message = "Исходный результат обновился. Откройте его заново перед повтором." });
            request = new(calculationRequest, reader.GetInt32(1));
        }
        return await Create(request, http, ct, baseline);
    }

    public async Task<IResult> List(Guid? id, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("""
            SELECT id,status,phase,placed,total,solver_seconds,attempts,elapsed_ms,created_at,updated_at,error,calculation_id,baseline_calculation_id IS NOT NULL
            FROM calculation_jobs WHERE ($1::uuid IS NULL OR id=$1) ORDER BY created_at DESC LIMIT 30
            """);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Uuid, (object?)id ?? DBNull.Value);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<object>();
        while (await reader.ReadAsync(ct)) rows.Add(new {
            id = reader.GetGuid(0), status = reader.GetString(1), phase = reader.GetString(2), placed = reader.GetInt32(3), total = reader.GetInt32(4),
            solverSeconds = reader.GetInt32(5), attempts = reader.GetInt32(6), elapsedMs = reader.GetInt64(7), createdAt = reader.GetDateTime(8), updatedAt = reader.GetDateTime(9),
            error = reader.IsDBNull(10) ? null : reader.GetString(10), calculationId = reader.IsDBNull(11) ? (Guid?)null : reader.GetGuid(11), hasBaseline = reader.GetBoolean(12)
        });
        return id is null ? Results.Ok(rows) : rows.Count == 0 ? Results.NotFound() : Results.Ok(rows[0]);
    }

    public async Task<IResult> ReadResult(Guid id, bool checkpoint, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand(checkpoint
            ? "SELECT checkpoint::text FROM calculation_jobs WHERE id=$1"
            : "SELECT result::text FROM calculation_jobs WHERE id=$1 AND status='completed'");
        cmd.Parameters.AddWithValue(id);
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is string json ? Results.Content(json, "application/json") : Results.NotFound(new { message = "Результат ещё не сохранён." });
    }

    public async Task<IResult> ReadBaseline(Guid id, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("""
            SELECT jsonb_build_object('placed', c.payload->'placed', 'unplaced', c.payload->'unplaced', 'quality', c.payload->'quality')::text
            FROM calculation_jobs j JOIN workload_calculations c ON c.id=j.baseline_calculation_id
            WHERE j.id=$1 AND j.status='completed'
            """);
        cmd.Parameters.AddWithValue(id);
        return await cmd.ExecuteScalarAsync(ct) is string json ? Results.Content(json, "application/json")
            : Results.NotFound(new { message = "Исходный вариант для сравнения не найден." });
    }

    public async Task<IResult> ChangeState(Guid id, bool resume, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand(resume ? """
            UPDATE calculation_jobs SET status='queued',phase='queued',error=NULL,lease_token=NULL,lease_until=NULL,updated_at=clock_timestamp()
            WHERE id=$1 AND (status IN ('paused','failed') OR status='completed' AND placed<total AND NOT EXISTS (SELECT 1 FROM workload_calculations c WHERE c.id=calculation_jobs.calculation_id AND c.applied))
            """ : """
            UPDATE calculation_jobs SET status=CASE WHEN status='queued' THEN 'paused' ELSE 'pausing' END,
                updated_at=clock_timestamp() WHERE id=$1 AND status IN ('queued','running')
            """);
        cmd.Parameters.AddWithValue(id);
        return await cmd.ExecuteNonQueryAsync(ct) == 1 ? Results.Ok(new { message = resume ? "Расчёт поставлен в очередь с сохранённым вариантом." : "Запрошена остановка с сохранением варианта." })
            : Results.Conflict(new { message = "Состояние задачи изменилось. Обновите список." });
    }

    internal async Task<ClaimedCalculation?> Claim(CancellationToken ct)
    {
        // Остановка переживает падение процесса: такую задачу нельзя снова запустить автоматически.
        await using (var reap = source.CreateCommand("""
            UPDATE calculation_jobs SET status='paused',phase='paused',lease_token=NULL,lease_until=NULL,updated_at=clock_timestamp()
            WHERE status='pausing' AND lease_until<clock_timestamp()
            """)) await reap.ExecuteNonQueryAsync(ct);
        await using var cmd = source.CreateCommand("""
            WITH next AS (
                SELECT id FROM calculation_jobs WHERE status='queued' OR (status='running' AND lease_until<clock_timestamp())
                ORDER BY created_at FOR UPDATE SKIP LOCKED LIMIT 1
            )
            UPDATE calculation_jobs j SET status='running',phase='preparing',attempts=attempts+1,
                lease_token=$1,lease_until=clock_timestamp()+interval '30 seconds',updated_at=clock_timestamp(),error=NULL
            FROM next WHERE j.id=next.id RETURNING j.id,j.input::text,j.solver_seconds,j.checkpoint::text
            """);
        var token = Guid.NewGuid();
        cmd.Parameters.AddWithValue(token);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new(reader.GetGuid(0), token, JsonSerializer.Deserialize<PreparedCalculation>(reader.GetString(1), Json)!,
            reader.GetInt32(2), reader.IsDBNull(3) ? null : JsonSerializer.Deserialize<CalculationCheckpoint>(reader.GetString(3), Json));
    }

    internal async Task<string?> Pulse(ClaimedCalculation job, CalculationCheckpoint? checkpoint, string phase, long elapsedDelta, CancellationToken ct)
    {
        await using var cmd = source.CreateCommand("""
            UPDATE calculation_jobs SET lease_until=clock_timestamp()+interval '30 seconds',updated_at=clock_timestamp(),
                checkpoint=COALESCE($3,checkpoint),placed=COALESCE($4,placed),phase=$5,elapsed_ms=elapsed_ms+$6
            WHERE id=$1 AND lease_token=$2 AND status IN ('running','pausing') AND lease_until>clock_timestamp()
            RETURNING status
            """);
        AddLease(cmd, job); AddCheckpoint(cmd, checkpoint);
        cmd.Parameters.AddWithValue(phase); cmd.Parameters.AddWithValue(elapsedDelta);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    internal async Task Finish(ClaimedCalculation job, CalculationCheckpoint? checkpoint, ComputedCalculation? computed,
        string state, long elapsedDelta, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        // Row lock + fencing token: старый процесс не может завершить задачу после передачи другому.
        await using var check = new NpgsqlCommand("SELECT status FROM calculation_jobs WHERE id=$1 AND lease_token=$2 AND lease_until>clock_timestamp() FOR UPDATE", connection, tx);
        AddLease(check, job);
        var current = await check.ExecuteScalarAsync(ct) as string;
        if (current is not ("running" or "pausing")) return;
        if (current == "pausing") { state = "paused"; computed = null; }
        Guid? resultId = null;
        if (computed is not null)
        {
            var response = JsonSerializer.SerializeToElement(computed.Response, Json);
            resultId = response.GetProperty("calculationId").GetGuid();
            await using var save = new NpgsqlCommand("INSERT INTO workload_calculations(id,payload) VALUES ($1,$2)", connection, tx);
            save.Parameters.AddWithValue(resultId.Value);
            save.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(computed.Snapshot, Json));
            await save.ExecuteNonQueryAsync(ct);
            checkpoint = new(computed.Snapshot.Placed, computed.Snapshot.Warnings);
        }
        await using var cmd = new NpgsqlCommand("""
            UPDATE calculation_jobs SET status=$5,phase=$5,checkpoint=COALESCE($3,checkpoint),placed=COALESCE($4,placed),
                result=$6,calculation_id=$7,lease_token=NULL,lease_until=NULL,updated_at=clock_timestamp(),elapsed_ms=elapsed_ms+$8,error=$9
            WHERE id=$1 AND lease_token=$2
            """, connection, tx);
        AddLease(cmd, job); AddCheckpoint(cmd, checkpoint); cmd.Parameters.AddWithValue(state);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, computed is null ? DBNull.Value : JsonSerializer.Serialize(computed.Response, Json));
        cmd.Parameters.AddWithValue(NpgsqlDbType.Uuid, (object?)resultId ?? DBNull.Value);
        cmd.Parameters.AddWithValue(elapsedDelta);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Text, state == "failed" ? "Расчёт прерван ошибкой сервера. Сохранённый вариант доступен; можно повторить попытку." : DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }

    private static void AddLease(NpgsqlCommand cmd, ClaimedCalculation job)
    { cmd.Parameters.AddWithValue(job.Id); cmd.Parameters.AddWithValue(job.Token); }
    private static void AddCheckpoint(NpgsqlCommand cmd, CalculationCheckpoint? checkpoint)
    {
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, checkpoint is null ? DBNull.Value : JsonSerializer.Serialize(checkpoint, Json));
        cmd.Parameters.AddWithValue(NpgsqlDbType.Integer, checkpoint is null ? DBNull.Value : checkpoint.Lessons.Length);
    }
}
