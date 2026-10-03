using StudyFlow.Shared;
var builder=WebApplication.CreateBuilder(args);
builder.Services.AddProblemDetails();builder.AddDatabase();
if((builder.Configuration["Publication:Key"]?.Length??0)<32)throw new InvalidOperationException("Publication__Key must contain at least 32 characters.");
foreach(var (name,key,fallback) in new[]{("identity","Identity:BaseUrl","http://localhost:5104/"),("catalog","Catalog:BaseUrl","http://localhost:5101/"),("published","Published:BaseUrl","http://localhost:5103/")})
    builder.Services.AddHttpClient(name,client=>{client.BaseAddress=new Uri(builder.Configuration[key]??fallback);client.Timeout=TimeSpan.FromSeconds(5);});
builder.Services.AddSingleton<CatalogClient>();builder.Services.AddSingleton<PlanningStore>();
var app=builder.Build();app.UseExceptionHandler();app.MapDatabaseHealth();
await app.MigrateAsync(typeof(PlanningStore).Assembly);
var routes=app.MapGroup("/api/planning").AddEndpointFilter<AccessFilter>();
routes.AddEndpointFilter(async (context,next)=>
{
    try{return await next(context);}
    catch(Exception ex) when(ex is HttpRequestException || ex is TaskCanceledException && !context.HttpContext.RequestAborted.IsCancellationRequested)
    {return Results.Json(new {message="Справочники временно недоступны. Изменения не сохранены."},statusCode:503);}
});
routes.MapGet("/lessons",async (PlanningStore store,CancellationToken ct)=>Results.Ok(await store.List(ct)));
routes.MapPost("/lessons",(LessonInput input,PlanningStore store,HttpContext http,CancellationToken ct)=>store.Save(null,input,http,ct));
routes.MapPut("/lessons/{id:int}",(int id,LessonInput input,PlanningStore store,HttpContext http,CancellationToken ct)=>store.Save(id,input,http,ct));
routes.MapDelete("/lessons/{id:int}",(int id,PlanningStore store,CancellationToken ct)=>store.Delete(id,ct));
routes.MapGet("/publications",async (PlanningStore store,CancellationToken ct)=>Results.Ok(await store.Publications(ct)));
routes.MapPost("/publish",(PlanningStore store,HttpContext http,CancellationToken ct)=>store.Publish(http,ct));
routes.MapPost("/publications/{revision:long}/retry",(long revision,PlanningStore store,CancellationToken ct)=>store.Retry(revision,ct));
app.Run();
