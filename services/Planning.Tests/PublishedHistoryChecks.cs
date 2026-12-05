using System.Net;
using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using StudyFlow.Shared;

static class PublishedHistoryChecks
{
    internal static async Task Run()
    {
        if (Environment.GetEnvironmentVariable("RUN_LEGACY_HISTORY_DB_CHECK") != "1") return;
        var connection = new NpgsqlConnectionStringBuilder {
            Host = "planning-db", Database = "legacy_live_history_test", Username = "studyflow",
            Password = Environment.GetEnvironmentVariable("POSTGRES_PASSWORD")
        };
        await using var source = NpgsqlDataSource.Create(connection.ConnectionString);
        await using (var setup = source.CreateCommand("CREATE TABLE IF NOT EXISTS publications(revision bigint PRIMARY KEY,payload jsonb NOT NULL)"))
            await setup.ExecuteNonQueryAsync();
        var origin = "generated:" + Guid.NewGuid() + ":1:1";
        var first = new PublicLesson(1,"История","03.06.2097","09:00","10:30","Тест","Преподаватель","101","2097-06-03",OriginKey:origin);
        var second = first with { Id=2, Subject="Вторая пара", OriginKey=origin+"2" };
        var moved = first with { StartsAt="11:00",EndsAt="12:30" };
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var snapshots = new[] {
            new ScheduleSnapshot(101,"Europe/Moscow",[first,second]),
            new ScheduleSnapshot(102,"Europe/Moscow",[moved,second],BaseRevision:101,PublicationKind:"single-correction"),
            new ScheduleSnapshot(103,"Europe/Moscow",[moved],BaseRevision:102,PublicationKind:"live-changes")
        };
        foreach (var snapshot in snapshots)
        {
            await using var insert = source.CreateCommand("INSERT INTO publications VALUES($1,$2) ON CONFLICT(revision) DO UPDATE SET payload=excluded.payload");
            insert.Parameters.AddWithValue(snapshot.Revision);
            insert.Parameters.AddWithValue(NpgsqlDbType.Jsonb,JsonSerializer.Serialize(snapshot,json));
            await insert.ExecuteNonQueryAsync();
        }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
            ["Publication:Key"] = new string('x',64)
        }).Build();
        var client = new PublishedClient(new FixtureClients(JsonSerializer.Serialize(snapshots[2],json)),configuration,source);
        var recovered = await client.Read(CancellationToken.None);
        if (!recovered.ProtectedOrigins!.Contains(origin) || recovered.CancelledLessons!.Single()!=second)
            throw new Exception("Старые прямые правки или отмены не восстановлены из PostgreSQL.");
        await using (var existing = await source.OpenConnectionAsync())
        await using (var transaction = await existing.BeginTransactionAsync())
            if ((await client.Read(CancellationToken.None,existing,transaction)).CancelledLessons!.Single()!=second)
                throw new Exception("История не прочитана в текущей транзакции Planning.");
        if(recovered.Lessons.Single()!=moved) throw new Exception("Чтение истории изменило рабочую пару.");
        await using (var count = source.CreateCommand("SELECT count(*) FROM publications WHERE revision BETWEEN 101 AND 103"))
            if ((long)(await count.ExecuteScalarAsync())! != 3) throw new Exception("Просмотр истории изменил публикации.");
        // A modern snapshot carries its own history and remains independent of this Planning connection.
        await source.DisposeAsync();
        var modern = new PublishedClient(new FixtureClients(JsonSerializer.Serialize(recovered,json)),configuration,source);
        if((await modern.Read(CancellationToken.None)).CancelledLessons!.Single()!=second)
            throw new Exception("История современного снимка потеряна.");
        Console.WriteLine("Старые прямые правки и отмены восстановлены через PublishedClient и PostgreSQL; новые снимки сохраняют историю самостоятельно.");
    }

    private sealed class FixtureClients(string payload) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new FixtureHandler(payload)) { BaseAddress=new Uri("http://history-fixture/") };
    }
    private sealed class FixtureHandler(string payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content=new StringContent(payload,Encoding.UTF8,"application/json") });
    }
}
