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
        using var client=clients.CreateClient("published");
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(client.Timeout);
        // Keep the original deadline, but do not buffer a second copy of the large response body.
        using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ScheduleSnapshot>(cancellationToken:deadline.Token)
            ?? throw new HttpRequestException("Пустой ответ опубликованного расписания.");
    }
}
