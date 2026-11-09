using StudyFlow.Shared;
sealed class PublishedClient(IHttpClientFactory clients,IConfiguration config)
{
    public async Task<ScheduleSnapshot> ReadDates(string[] dates,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Post,"api/internal/occupancy");
        request.Headers.Add("X-Publish-Key",config["Publication:Key"]);
        request.Content=JsonContent.Create(dates);
        using var response=await clients.CreateClient("published").SendAsync(request,ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ScheduleSnapshot>(cancellationToken:ct)
            ?? throw new HttpRequestException("Пустой ответ опубликованного расписания.");
    }
    public async Task<ScheduleSnapshot> Read(CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,"api/internal/snapshot");
        request.Headers.Add("X-Publish-Key",config["Publication:Key"]);
        using var response=await clients.CreateClient("published").SendAsync(request,ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ScheduleSnapshot>(cancellationToken:ct)
            ?? throw new HttpRequestException("Пустой ответ опубликованного расписания.");
    }
}
