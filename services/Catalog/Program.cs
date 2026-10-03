using Npgsql;
using StudyFlow.Shared;
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddProblemDetails();
builder.AddDatabase();
builder.Services.AddSingleton<CatalogStore>();
builder.Services.AddHttpClient("identity", client =>
{
    client.BaseAddress=new Uri(builder.Configuration["Identity:BaseUrl"] ?? "http://localhost:5104/");
    client.Timeout=TimeSpan.FromSeconds(5);
});
var app=builder.Build();
app.UseExceptionHandler();
app.MapDatabaseHealth();
await app.MigrateAsync(typeof(CatalogStore).Assembly);
var catalog=app.MapGroup("/api/catalog").AddEndpointFilter<AccessFilter>();
catalog.MapGet("/snapshot",async (CatalogStore store,CancellationToken ct)=>Results.Ok(await store.SnapshotAsync(ct)));
catalog.MapGet("/{kind}", async Task<IResult> (string kind, CatalogStore store, CancellationToken ct) =>
    CatalogStore.Known(kind) ? Results.Ok(await store.ListAsync(kind,ct)) : Results.NotFound());
catalog.MapPost("/{kind}", async Task<IResult> (string kind, CatalogInput input, CatalogStore store, CancellationToken ct) =>
{
    if(!CatalogStore.Known(kind)) return Results.NotFound();
    var error=CatalogStore.Validate(kind,input); if(error is not null) return Results.BadRequest(new { message=error });
    try { var entry=await store.SaveAsync(kind,null,input,ct); return Results.Created($"/api/catalog/{kind}/{entry!.Id}",entry); }
    catch(PostgresException ex) when(ex.SqlState is "23505" or "23503") { return Results.Conflict(new { message=ex.SqlState=="23505" ? "Запись с таким названием или кодом уже существует." : "Связанная запись не существует. Обновите справочники." }); }
});
catalog.MapPut("/{kind}/{id:int}", async Task<IResult> (string kind,int id,CatalogInput input,CatalogStore store,CancellationToken ct) =>
{
    if(!CatalogStore.Known(kind)) return Results.NotFound();
    var error=CatalogStore.Validate(kind,input); if(error is not null) return Results.BadRequest(new { message=error });
    try { var entry=await store.SaveAsync(kind,id,input,ct); return entry is null ? Results.NotFound() : Results.Ok(entry); }
    catch(PostgresException ex) when(ex.SqlState is "23505" or "23503") { return Results.Conflict(new { message=ex.SqlState=="23505" ? "Запись с таким названием или кодом уже существует." : "Связанная запись не существует. Обновите справочники." }); }
});
catalog.MapDelete("/{kind}/{id:int}", async Task<IResult> (string kind,int id,CatalogStore store,CancellationToken ct) =>
{
    if(!CatalogStore.Known(kind)) return Results.NotFound();
    try { return await store.DeleteAsync(kind,id,ct) ? Results.NoContent() : Results.NotFound(); }
    catch(PostgresException ex) when(ex.SqlState=="23503") { return Results.Conflict(new { message="Запись используется. Сначала уберите связи с ней." }); }
});
app.Run();
