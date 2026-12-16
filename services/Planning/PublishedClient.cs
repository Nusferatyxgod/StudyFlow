using StudyFlow.Shared;
using Npgsql;
using System.Text.Json;
sealed class PublishedClient(IHttpClientFactory clients,IConfiguration config,NpgsqlDataSource source)
{
    public async Task<ScheduleSnapshot> ReadDates(string[] dates,CancellationToken ct,int? includeLessonId=null)
    {
        var path="api/internal/occupancy"+(includeLessonId is int id ? $"?includeLessonId={id}" : "");
        using var request=new HttpRequestMessage(HttpMethod.Post,path);
        request.Headers.Add("X-Publish-Key",config["Publication:Key"]);
        request.Content=JsonContent.Create(dates);
        using var response=await clients.CreateClient("published").SendAsync(request,ct);
        response.EnsureSuccessStatusCode();
        // Older read services ignore includeLessonId: never mistake that for a deleted lesson.
        if (includeLessonId.HasValue && !response.Headers.Contains("X-Included-Lesson"))
            return await Read(ct);
        return await response.Content.ReadFromJsonAsync<ScheduleSnapshot>(cancellationToken:ct)
            ?? throw new HttpRequestException("Пустой ответ опубликованного расписания.");
    }
    public async Task<ScheduleSnapshot> Read(CancellationToken ct,NpgsqlConnection? connection=null,NpgsqlTransaction? transaction=null)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,"api/internal/snapshot");
        request.Headers.Add("X-Publish-Key",config["Publication:Key"]);
        using var client=clients.CreateClient("published");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(client.Timeout);
        // Keep the original deadline, but do not buffer a second copy of the large response body.
        using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
        response.EnsureSuccessStatusCode();
        var snapshot = await response.Content.ReadFromJsonAsync<ScheduleSnapshot>(cancellationToken:deadline.Token)
            ?? throw new HttpRequestException("Пустой ответ опубликованного расписания.");
        if (snapshot.ProtectedOrigins is not null) return snapshot;
        await using var command = connection is null ? source.CreateCommand(PublishedHistory.Query)
            : new NpgsqlCommand(PublishedHistory.Query,connection,transaction);
        command.CommandTimeout = 300;
        command.Parameters.AddWithValue(snapshot.Revision);
        var changes = new List<HistoricalPublicChange>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        while (await reader.ReadAsync(ct))
            changes.Add(new(reader.IsDBNull(0) ? null : JsonSerializer.Deserialize<PublicLesson>(reader.GetString(0), json),
                reader.IsDBNull(1) ? null : JsonSerializer.Deserialize<PublicLesson>(reader.GetString(1), json)));
        return PublishedHistory.Recover(snapshot, changes);
    }
}
