using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using StudyFlow.Shared;

record PublicationPreviewInput(int Version, int[]? LessonIds = null);
record PublicationConfirmation(bool AcknowledgeSourceWarnings);
sealed class ImportPublisher(NpgsqlDataSource source, IHttpClientFactory clients, IConfiguration config, PlanningStore planning, CatalogClient catalog)
{
    private async Task<ScheduleSnapshot> Current(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/internal/snapshot");
        request.Headers.Add("X-Publish-Key", config["Publication:Key"]);
        using var response = await clients.CreateClient("published").SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ScheduleSnapshot>(cancellationToken: ct))!;
    }
    public async Task<IResult> Preview(Guid id, PublicationPreviewInput input, HttpContext http, CancellationToken ct)
    {
        ImportDocument document;
        await using (var read = source.CreateCommand("SELECT state,version,payload::text FROM imported_drafts WHERE id=$1"))
        {
            read.Parameters.AddWithValue(id);
            await using var reader = await read.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return Results.NotFound();
            if (reader.GetString(0) != "draft" || reader.GetInt32(1) != input.Version)
                return Results.Conflict(new { message = "Черновик изменился или импорт ещё не подтверждён. Обновите отчёт." });
            document = JsonSerializer.Deserialize<ImportDocument>(reader.GetString(2), DgtuImport.Json)!;
        }
        var plan = ImportPublicationModel.Build(id, input.Version, document, await Current(ct), input.LessonIds, await catalog.ReadAsync(http,ct));
        await using var save = source.CreateCommand("INSERT INTO import_publication_plans(id,draft_id,payload) VALUES ($1,$2,$3)");
        save.Parameters.AddWithValue(plan.Id); save.Parameters.AddWithValue(id);
        save.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(plan, DgtuImport.Json));
        await save.ExecuteNonQueryAsync(ct);
        return Results.Ok(new { plan.Id, plan.SourceVersion, plan.BaseRevision, plan.Added, plan.Changed, plan.Removed, plan.Unchanged,
            plan.Changes, plan.ChangesTruncated, plan.LessonIds, plan.PreservedLiveEdits, notice = ImportPublicationModel.Notice });
    }
    public async Task<IResult> Confirm(Guid id, Guid planId, PublicationConfirmation input, HttpContext http, CancellationToken ct)
    {
        if (!input.AcknowledgeSourceWarnings) return Results.BadRequest(new { message = "Подтвердите публикацию снимка с непроверенными ограничениями." });
        ScheduleSnapshot snapshot;
        await using (var connection = await source.OpenConnectionAsync(ct))
        await using (var tx = await connection.BeginTransactionAsync(ct))
        {
            await PlanningStore.Lock(connection, tx, ct);
            ImportPublicationPlan plan;
            long? existing;
            await using (var read = new NpgsqlCommand("SELECT payload::text,publication_revision FROM import_publication_plans WHERE id=$1 AND draft_id=$2 FOR UPDATE", connection, tx))
            {
                read.Parameters.AddWithValue(planId); read.Parameters.AddWithValue(id);
                await using var reader = await read.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct)) return Results.NotFound();
                plan = JsonSerializer.Deserialize<ImportPublicationPlan>(reader.GetString(0), DgtuImport.Json)!;
                existing = reader.IsDBNull(1) ? null : reader.GetInt64(1);
            }
            if (existing is long revision)
            {
                await using var read = new NpgsqlCommand("SELECT payload::text FROM publications WHERE revision=$1", connection, tx);
                read.Parameters.AddWithValue(revision);
                snapshot = JsonSerializer.Deserialize<ScheduleSnapshot>((string)(await read.ExecuteScalarAsync(ct))!, DgtuImport.Json)!;
            }
            else
            {
                ImportDocument document;
                await using (var read = new NpgsqlCommand("SELECT state,version,payload::text FROM imported_drafts WHERE id=$1 FOR UPDATE", connection, tx))
                {
                    read.Parameters.AddWithValue(id);
                    await using var reader = await read.ExecuteReaderAsync(ct);
                    if (!await reader.ReadAsync(ct)) return Results.NotFound();
                    if (reader.GetString(0) != "draft" || reader.GetInt32(1) != plan.SourceVersion)
                        return Results.Conflict(new { message = "Черновик изменился. Подготовьте новый просмотр публикации." });
                    document = JsonSerializer.Deserialize<ImportDocument>(reader.GetString(2), DgtuImport.Json)!;
                }
                var current = await Current(ct);
                if (current.Revision != plan.BaseRevision)
                    return Results.Conflict(new { message = "Опубликованное расписание изменилось. Подготовьте новый просмотр публикации." });
                var refreshed = ImportPublicationModel.Build(id, plan.SourceVersion, document, current, plan.LessonIds, await catalog.ReadAsync(http, ct));
                var prefix = $"import:{id}:";
                var keys = plan.LessonIds?.Select(lessonId => prefix + lessonId).ToHashSet(StringComparer.Ordinal);
                PublicLesson[] Selected(ScheduleSnapshot value) => value.Lessons.Where(lesson =>
                    lesson.OriginKey?.StartsWith(prefix, StringComparison.Ordinal) == true &&
                    (keys is null || keys.Contains(lesson.OriginKey))).ToArray();
                if (JsonSerializer.Serialize(Selected(refreshed.Snapshot), DgtuImport.Json) != JsonSerializer.Serialize(Selected(plan.Snapshot), DgtuImport.Json) ||
                    !(refreshed.Snapshot.Groups ?? []).SequenceEqual(plan.Snapshot.Groups ?? [], StringComparer.Ordinal))
                    return Results.Conflict(new { message = "Справочники или сопоставления изменились. Подготовьте новый просмотр публикации." });
                await using var create = new NpgsqlCommand("INSERT INTO publications(payload) VALUES ('{}'::jsonb) RETURNING revision", connection, tx);
                var next = (long)(await create.ExecuteScalarAsync(ct))!;
                snapshot = plan.Snapshot with { Revision = next };
                await using var save = new NpgsqlCommand("UPDATE publications SET payload=$1 WHERE revision=$2", connection, tx);
                save.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(snapshot, DgtuImport.Json));
                save.Parameters.AddWithValue(next);
                await save.ExecuteNonQueryAsync(ct);
                await using var link = new NpgsqlCommand("UPDATE import_publication_plans SET publication_revision=$1 WHERE id=$2", connection, tx);
                link.Parameters.AddWithValue(next); link.Parameters.AddWithValue(planId);
                await link.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        return await planning.Deliver(snapshot, ct);
    }
}
