using HomePort.Web.Hosting;

if (args is ["--healthcheck", ..])
{
    return await HealthProbe.RunAsync(args.Length > 1 ? args[1] : "http://127.0.0.1:8080/healthz");
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHealthChecks();

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();
app.MapHealthChecks("/healthz");

await app.RunAsync();
return 0;

// Lets WebApplicationFactory<Program> find the entry point in tests.
public partial class Program;
