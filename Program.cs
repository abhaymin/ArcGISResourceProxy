using ArcGISResourceProxy;

if (args.Contains("--selfcheck")) return SelfCheck.Run();

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(new ProxyConfigStore(builder.Environment.ContentRootPath, builder.Configuration["ProxyConfigFile"]));
builder.Services.AddSingleton<ResourceProxy>();

var app = builder.Build();

// No static files are served, so proxy.config / proxy.config.json cannot be downloaded.
RequestDelegate proxy = context => context.RequestServices.GetRequiredService<ResourceProxy>().ProcessRequest(context);
app.Map("/proxy.ashx", proxy);
app.Map("/proxy", proxy);

app.Run();
return 0;
