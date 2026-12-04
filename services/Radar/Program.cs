using StudyFlow.Shared;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 4096);
builder.Services.AddProblemDetails();
builder.AddDatabase();
builder.Services.AddSingleton<RadarStore>();
builder.Services.AddHttpClient("identity", client =>
{
    client.BaseAddress = new Uri(builder.Configuration["Identity:BaseUrl"] ?? "http://localhost:5104/");
    client.Timeout = TimeSpan.FromSeconds(5);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AllowAutoRedirect = false,
    UseCookies = false
});

var app = builder.Build();
app.UseExceptionHandler();
app.MapDatabaseHealth();
await app.MigrateAsync(typeof(RadarStore).Assembly);

var tasks = app.MapGroup("/api/radar").AddEndpointFilter<StudentAccessFilter>();
tasks.MapGet("/tasks", async (HttpContext http, RadarStore store, CancellationToken ct) =>
    Results.Ok(await store.ListAsync(StudentAccessFilter.UserId(http), ct)));
tasks.MapPost("/tasks", async Task<IResult> (TaskInput input, HttpContext http, RadarStore store, CancellationToken ct) =>
{
    var task = RadarStore.Validate(input.Title, input.Subject, input.DueDate, out var error);
    if (task is null) return Results.BadRequest(new { message = error });
    var saved = await store.CreateAsync(StudentAccessFilter.UserId(http), task, ct);
    return saved is null
        ? Results.Conflict(new { message = $"Можно сохранить не больше {RadarStore.Limit} задач. Удалите ненужные и попробуйте ещё раз." })
        : Results.Created($"/api/radar/tasks/{saved.Id}", saved);
});
tasks.MapPut("/tasks/{id:int}", async Task<IResult> (int id, TaskEdit input, HttpContext http, RadarStore store, CancellationToken ct) =>
{
    var task = RadarStore.Validate(input.Title, input.Subject, input.DueDate, out var error);
    if (task is null) return Results.BadRequest(new { message = error });
    if (input.Completed is not bool completed)
        return Results.BadRequest(new { message = "Укажите, выполнена ли задача." });
    var saved = await store.UpdateAsync(StudentAccessFilter.UserId(http), id, task, completed, ct);
    return saved is null ? Results.NotFound() : Results.Ok(saved);
});
tasks.MapDelete("/tasks/{id:int}", async Task<IResult> (int id, HttpContext http, RadarStore store, CancellationToken ct) =>
    await store.DeleteAsync(StudentAccessFilter.UserId(http), id, ct) ? Results.NoContent() : Results.NotFound());
app.Run();

record TaskInput(string? Title, string? Subject, string? DueDate);
record TaskEdit(string? Title, string? Subject, string? DueDate, bool? Completed);
