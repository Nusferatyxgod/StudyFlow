using StudyFlow.Shared;
var builder=WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = DgtuImport.MaxArchiveBytes + 1L);
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options => options.MultipartBodyLengthLimit = DgtuImport.MaxArchiveBytes);
builder.Services.AddProblemDetails();builder.AddDatabase();
if((builder.Configuration["Publication:Key"]?.Length??0)<32)throw new InvalidOperationException("Publication__Key must contain at least 32 characters.");
foreach(var (name,key,fallback) in new[]{("identity","Identity:BaseUrl","http://localhost:5104/"),("catalog","Catalog:BaseUrl","http://localhost:5101/"),("published","Published:BaseUrl","http://localhost:5103/")})
    builder.Services.AddHttpClient(name,client=>{client.BaseAddress=new Uri(builder.Configuration[key]??fallback);client.Timeout=TimeSpan.FromSeconds(name == "published" ? 300 : 5);});
builder.Services.AddSingleton<PublishedClient>();builder.Services.AddSingleton<OccupancyReader>();builder.Services.AddSingleton<CatalogClient>();builder.Services.AddSingleton<PlanningStore>();builder.Services.AddSingleton<ImportStore>();builder.Services.AddSingleton<ImportPublisher>();
builder.Services.AddSingleton<WorkloadStore>();
builder.Services.AddSingleton<UnavailabilityStore>();
builder.Services.AddSingleton<CalendarStore>();
builder.Services.AddSingleton<WorkloadCalculation>();
builder.Services.AddSingleton<CalculationJobs>();
builder.Services.AddHostedService<CalculationWorker>();
builder.Services.AddSingleton<GeneratedPublisher>();
var app=builder.Build();app.UseExceptionHandler();app.MapDatabaseHealth();
await app.MigrateAsync(typeof(PlanningStore).Assembly);
var routes=app.MapGroup("/api/planning").AddEndpointFilter<AccessFilter>();
routes.AddEndpointFilter(async (context,next)=>
{
    try{return await next(context);}
    catch(Exception ex) when(context.HttpContext.Request.Path.StartsWithSegments("/api/planning/imports") && ex is InvalidDataException or System.Text.Json.JsonException or System.Xml.XmlException or KeyNotFoundException or InvalidOperationException or FormatException)
    {return Results.BadRequest(new {message=ex is InvalidDataException ? ex.Message : "Некорректная структура архива или запроса."});}
    catch(Exception ex) when(ex is HttpRequestException || ex is TaskCanceledException && !context.HttpContext.RequestAborted.IsCancellationRequested)
    {return Results.Json(new {message="Зависимый сервис временно недоступен. Повторите запрос."},statusCode:503);}
});
routes.MapGet("/lessons",async (PlanningStore store,CancellationToken ct)=>Results.Ok(await store.List(ct)));
routes.MapPost("/suggestions",(SuggestionInput input,PlanningStore store,HttpContext http,CancellationToken ct)=>store.Suggest(input,http,ct));
routes.MapGet("/workload",(WorkloadStore store,CancellationToken ct)=>store.List(ct));
routes.MapPost("/workload",(WorkloadChange input,WorkloadStore store,HttpContext http,CancellationToken ct)=>store.Save(null,input,http,ct));
routes.MapPut("/workload/{id:int}",(int id,WorkloadChange input,WorkloadStore store,HttpContext http,CancellationToken ct)=>store.Save(id,input,http,ct));
routes.MapDelete("/workload/{id:int}",(int id,int version,WorkloadStore store,CancellationToken ct)=>store.Delete(id,version,ct));
routes.MapGet("/unavailability",(UnavailabilityStore store,CancellationToken ct)=>store.List(ct));
routes.MapGet("/unavailability/{id:int}",(int id,UnavailabilityStore store,CancellationToken ct)=>store.Find(id,ct));
routes.MapPost("/unavailability",(UnavailabilityChange input,UnavailabilityStore store,HttpContext http,CancellationToken ct)=>store.Save(null,input,http,ct));
routes.MapPut("/unavailability/{id:int}",(int id,UnavailabilityChange input,UnavailabilityStore store,HttpContext http,CancellationToken ct)=>store.Save(id,input,http,ct));
routes.MapDelete("/unavailability/{id:int}",(int id,int version,UnavailabilityStore store,CancellationToken ct)=>store.Delete(id,version,ct));
routes.MapGet("/calendars",(CalendarStore store,CancellationToken ct)=>store.List(ct));
routes.MapPost("/calendars",(CalendarChange input,CalendarStore store,CancellationToken ct)=>store.Save(null,input,ct));
routes.MapPut("/calendars/{id:int}",(int id,CalendarChange input,CalendarStore store,CancellationToken ct)=>store.Save(id,input,ct));
routes.MapDelete("/calendars/{id:int}",(int id,int version,CalendarStore store,CancellationToken ct)=>store.Delete(id,version,ct));
routes.MapPost("/calculation-jobs",(CalculationJobInput input,CalculationJobs jobs,HttpContext http,CancellationToken ct)=>jobs.Create(input,http,ct));
routes.MapGet("/calculation-jobs",(CalculationJobs jobs,CancellationToken ct)=>jobs.List(null,ct));
routes.MapGet("/calculation-jobs/{id:guid}",(Guid id,CalculationJobs jobs,CancellationToken ct)=>jobs.List(id,ct));
routes.MapGet("/calculation-jobs/{id:guid}/result",(Guid id,CalculationJobs jobs,CancellationToken ct)=>jobs.ReadResult(id,false,ct));
routes.MapGet("/calculation-jobs/{id:guid}/baseline",(Guid id,CalculationJobs jobs,CancellationToken ct)=>jobs.ReadBaseline(id,ct));
routes.MapGet("/calculation-jobs/{id:guid}/checkpoint",(Guid id,CalculationJobs jobs,CancellationToken ct)=>jobs.ReadResult(id,true,ct));
routes.MapPost("/calculation-jobs/{id:guid}/pause",(Guid id,CalculationJobs jobs,CancellationToken ct)=>jobs.ChangeState(id,false,ct));
routes.MapPost("/calculation-jobs/{id:guid}/rerun",(Guid id,Guid? expectedCalculationId,CalculationJobs jobs,HttpContext http,CancellationToken ct)=>jobs.Rerun(id,expectedCalculationId,http,ct));
routes.MapPost("/calculation-jobs/{id:guid}/resume",(Guid id,CalculationJobs jobs,CancellationToken ct)=>jobs.ChangeState(id,true,ct));
routes.MapPost("/workload-calculation/preview",(WorkloadCalculationInput input,WorkloadCalculation store,HttpContext http,CancellationToken ct)=>store.Preview(input,http,ct));
routes.MapPost("/workload-calculation/preview-stream",(WorkloadCalculationInput input,WorkloadCalculation store,HttpContext http,ILoggerFactory logs,CancellationToken ct)=>CalculationStream.Run(input,store,http,logs,ct));
routes.MapPost("/workload-calculation/{id:guid}/apply",(Guid id,WorkloadCalculation store,HttpContext http,CancellationToken ct)=>store.Apply(id,http,ct));
routes.MapGet("/generated-drafts",(WorkloadCalculation store,CancellationToken ct)=>store.Drafts(ct));
routes.MapPut("/generated-drafts/{id:guid}/lessons/{workloadId:int}/{number:int}",(Guid id,int workloadId,int number,GeneratedLessonChange input,WorkloadCalculation store,HttpContext http,CancellationToken ct)=>store.EditLesson(id,workloadId,number,input,http,ct));
routes.MapDelete("/generated-drafts/{id:guid}/lessons/{workloadId:int}/{number:int}",(Guid id,int workloadId,int number,int version,WorkloadCalculation store,HttpContext http,CancellationToken ct)=>store.ChangeRemoval(id,workloadId,number,version,false,http,ct));
routes.MapPut("/generated-drafts/{id:guid}/lessons/{workloadId:int}/{number:int}/restore",(Guid id,int workloadId,int number,LessonRemoval input,WorkloadCalculation store,HttpContext http,CancellationToken ct)=>store.ChangeRemoval(id,workloadId,number,input.Version,true,http,ct));
routes.MapDelete("/generated-drafts/{id:guid}",(Guid id,WorkloadCalculation store,CancellationToken ct)=>store.DeleteDraft(id,ct));
routes.MapPost("/generated-drafts/{id:guid}/publication-preview",(Guid id,GeneratedPublisher store,HttpContext http,CancellationToken ct)=>store.Preview(id,http,ct));
routes.MapPost("/generated-drafts/{id:guid}/publication-preview-selected",async (Guid id,GeneratedPublicationSelection input,GeneratedPublisher store,HttpContext http,CancellationToken ct)=>input.Lessons is null ? (IResult)Results.BadRequest(new { message = "Выберите занятия." }) : await store.Preview(id,http,ct,input.Lessons));
routes.MapPost("/generated-drafts/{id:guid}/publication-plans/{planId:guid}/confirm",(Guid id,Guid planId,GeneratedPublisher store,HttpContext http,CancellationToken ct)=>store.Confirm(id,planId,http,ct));
routes.MapPost("/lessons",(LessonInput input,PlanningStore store,HttpContext http,CancellationToken ct)=>store.Save(null,input,http,ct));
routes.MapPut("/lessons/{id:int}",(int id,LessonInput input,PlanningStore store,HttpContext http,CancellationToken ct)=>store.Save(id,input,http,ct));
routes.MapDelete("/lessons/{id:int}",(int id,PlanningStore store,CancellationToken ct)=>store.Delete(id,ct));
routes.MapGet("/publications",async (PlanningStore store,CancellationToken ct)=>Results.Ok(await store.Publications(ct)));
routes.MapPost("/publish",(PlanningStore store,HttpContext http,CancellationToken ct)=>store.Publish(http,ct));
routes.MapPost("/publications/{revision:long}/retry",(long revision,PlanningStore store,CancellationToken ct)=>store.Retry(revision,ct));
routes.MapPost("/imports/preview",()=>Results.Json(new { message="Загрузка ZIP удалена. Выберите папку JSON в планировании." },statusCode:410));
routes.MapPost("/imports/excel/preview",(ImportStore store,HttpContext http,CancellationToken ct)=>store.ExcelPreview(http,ct));
routes.MapPost("/imports/json/preview",(ImportStore store,HttpContext http,CancellationToken ct)=>store.JsonPreview(http,ct));
routes.MapGet("/imports",(ImportStore store,CancellationToken ct)=>store.List(ct));
routes.MapGet("/imports/{id:guid}",(Guid id,ImportStore store,HttpContext http,CancellationToken ct)=>store.Get(id,http,ct));
routes.MapGet("/imports/{id:guid}/lessons",(Guid id,string? group,string? from,string? to,int? page,bool? removed,ImportStore store,CancellationToken ct)=>store.Lessons(id,group,from,to,page,removed,ct));
routes.MapGet("/imports/{id:guid}/archive",(Guid id,ImportStore store,CancellationToken ct)=>store.Archive(id,ct));
routes.MapPost("/imports/{id:guid}/catalog-files",(Guid id,ImportStore store,CancellationToken ct)=>store.CatalogFiles(id,ct));
routes.MapPost("/imports/{id:guid}/confirm",(Guid id,ConfirmImport input,ImportStore store,HttpContext http,CancellationToken ct)=>store.Confirm(id,input,http,ct));
routes.MapPost("/imports/{id:guid}/publication-preview",(Guid id,PublicationPreviewInput input,ImportPublisher store,HttpContext http,CancellationToken ct)=>store.Preview(id,input,http,ct));
routes.MapPost("/imports/{id:guid}/publication-plans/{planId:guid}/confirm",(Guid id,Guid planId,PublicationConfirmation input,ImportPublisher store,HttpContext http,CancellationToken ct)=>store.Confirm(id,planId,input,http,ct));
routes.MapPut("/imports/{id:guid}/mapping",(Guid id,MappingChange input,ImportStore store,HttpContext http,CancellationToken ct)=>store.Mapping(id,input,http,ct));
routes.MapPost("/imports/{id:guid}/merge",(Guid id,MergeChange input,ImportStore store,HttpContext http,CancellationToken ct)=>store.Merge(id,input,http,ct));
routes.MapPut("/imports/{id:guid}/lessons/{lessonId:int}",(Guid id,int lessonId,LessonChange input,ImportStore store,HttpContext http,CancellationToken ct)=>store.Lesson(id,lessonId,input,http,ct));
routes.MapDelete("/imports/{id:guid}/lessons/{lessonId:int}",(Guid id,int lessonId,int version,ImportStore store,HttpContext http,CancellationToken ct)=>store.RemoveLesson(id,lessonId,version,http,ct));
routes.MapPut("/imports/{id:guid}/lessons/{lessonId:int}/restore",(Guid id,int lessonId,LessonRemoval input,ImportStore store,HttpContext http,CancellationToken ct)=>store.RestoreLesson(id,lessonId,input,http,ct));
routes.MapPut("/imports/{id:guid}/availability",(Guid id,AvailabilityInput input,ImportStore store,HttpContext http,CancellationToken ct)=>store.Availability(id,input,http,ct));
routes.MapPost("/imports/{id:guid}/calculate",(Guid id,CalculationInput input,ImportStore store,HttpContext http,CancellationToken ct)=>store.Calculate(id,input,http,ct));
routes.MapGet("/imports/{id:guid}/calculations/{calculationId:guid}",(Guid id,Guid calculationId,ImportStore store,CancellationToken ct)=>store.GetCalculation(id,calculationId,ct));
routes.MapPost("/imports/{id:guid}/calculations/{calculationId:guid}/apply",(Guid id,Guid calculationId,ImportStore store,HttpContext http,CancellationToken ct)=>store.ApplyCalculation(id,calculationId,http,ct));
app.Run();
