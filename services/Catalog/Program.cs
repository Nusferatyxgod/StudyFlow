using Npgsql;
using StudyFlow.Shared;
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options=>options.Limits.MaxRequestBodySize=CatalogImportModel.MaxBytes+65536L);
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options=>options.MultipartBodyLengthLimit=CatalogImportModel.MaxBytes);
builder.Services.AddProblemDetails();
builder.AddDatabase();
builder.Services.AddSingleton<CatalogStore>();
builder.Services.AddSingleton<CatalogImportStore>();
builder.Services.AddHttpClient("identity", client =>
{
    client.BaseAddress=new Uri(builder.Configuration["Identity:BaseUrl"] ?? "http://localhost:5104/");
    client.Timeout=TimeSpan.FromSeconds(5);
});
var app=builder.Build();
app.UseExceptionHandler();
app.MapDatabaseHealth();
await app.MigrateAsync(typeof(CatalogStore).Assembly);
// Only initdb in the local release creates this marker, and only on an empty
// physical database. Applied SQL migrations keep their original checksums.
await using (var cleanBootstrap = app.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand("""
    DO $$
    BEGIN
      PERFORM pg_advisory_xact_lock(902103);
      IF to_regclass('public.studyflow_clean_catalog_bootstrap') IS NOT NULL THEN
        DELETE FROM rooms WHERE (id,name) IN ((1,'Аудитория 201'),(2,'Лаборатория 305'),(3,'Аудитория 101'));
        DELETE FROM equipment WHERE (id,name) IN ((1,'Проектор'),(2,'Компьютеры'));
        DELETE FROM subjects WHERE (id,name,code) IN ((1,'Базы данных','DB'),(2,'Математика','MATH'),(3,'Программирование','PROG'));
        DELETE FROM teachers WHERE (id,name) IN ((1,'Иванова А. В.'),(2,'Петров И. С.'),(3,'Смирнов Д. А.'));
        DELETE FROM student_groups WHERE (id,name) IN ((1,'ИС-21'),(2,'ИС-22'));
        DROP TABLE studyflow_clean_catalog_bootstrap;
      END IF;
    END $$;
    """))
{
    await cleanBootstrap.ExecuteNonQueryAsync();
}
var catalog=app.MapGroup("/api/catalog").AddEndpointFilter<AccessFilter>();
catalog.AddEndpointFilter(async (context,next)=>
{
    try { return await next(context); }
    catch(Exception ex) when(context.HttpContext.Request.Path.StartsWithSegments("/api/catalog/imports") && ex is InvalidDataException or System.Text.Json.JsonException or InvalidOperationException or FormatException)
    { return Results.BadRequest(new { message=ex is InvalidDataException?ex.Message:"Некорректная структура JSON справочников." }); }
    catch(PostgresException ex) when(context.HttpContext.Request.Path.StartsWithSegments("/api/catalog/imports") && ex.SqlState is "23505" or "23503")
    { return Results.Conflict(new { message="Конфликт названий, кодов или связей. Изменения импорта отменены; обновите просмотр." }); }
});
catalog.MapPost("/imports/preview",(CatalogImportStore store,HttpContext http,CancellationToken ct)=>store.Preview(http,ct));
catalog.MapPost("/imports/{id:guid}/confirm",(Guid id,CatalogImportStore store,CancellationToken ct)=>store.Confirm(id,ct));
catalog.MapPost("/imports/{id:guid}/source",(Guid id,CatalogImportStore store,CancellationToken ct)=>store.Archive(id,ct));
catalog.MapGet("/snapshot",async (CatalogStore store,CancellationToken ct)=>Results.Ok(await store.SnapshotAsync(ct)));
CharacteristicRoutes.Map(catalog);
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
    if(kind=="subjects" && input.TeacherIds is not null && input.ExpectedTeacherIds is null)
        return Results.BadRequest(new { message="Для изменения закреплений передайте исходный список expectedTeacherIds." });
    try { var entry=await store.SaveAsync(kind,id,input,ct); return entry is null ? Results.NotFound() : Results.Ok(entry); }
    catch(CatalogConflictException ex) { return Results.Conflict(new { message=ex.Message }); }
    catch(PostgresException ex) when(ex.SqlState is "23505" or "23503") { return Results.Conflict(new { message=ex.SqlState=="23505" ? "Запись с таким названием или кодом уже существует." : "Связанная запись не существует. Обновите справочники." }); }
});
catalog.MapDelete("/{kind}/{id:int}", async Task<IResult> (string kind,int id,CatalogStore store,CancellationToken ct) =>
{
    if(!CatalogStore.Known(kind)) return Results.NotFound();
    try { return await store.DeleteAsync(kind,id,ct) ? Results.NoContent() : Results.NotFound(); }
    catch(PostgresException ex) when(ex.SqlState=="23503") { return Results.Conflict(new { message="Запись используется. Сначала уберите связи с ней." }); }
});
app.Run();

