using ArcGISResourceProxy;

var builder = WebApplication.CreateBuilder(args);
// Read when first used, so test hosts and environment variables can set ProxyConfigFile.
builder.Services.AddSingleton(sp => new ProxyConfigStore(
	sp.GetRequiredService<IWebHostEnvironment>().ContentRootPath,
	sp.GetRequiredService<IConfiguration>()["ProxyConfigFile"]));
builder.Services.AddSingleton<ResourceProxy>();

var app = builder.Build();

// No static files are served, so proxy.config / proxy.config.json cannot be downloaded.
RequestDelegate proxy = context => context.RequestServices.GetRequiredService<ResourceProxy>().ProcessRequest(context);
app.Map("/proxy.ashx", proxy);
app.Map("/proxy", proxy);

app.Run();

public partial class Program; // entry point for WebApplicationFactory in the integration tests
