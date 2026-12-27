using System.Diagnostics;
using DesktopHealth.Dashboard.Components;
using DesktopHealth.Dashboard.Data;
using DesktopHealth.Dashboard.Health;
using Microsoft.Extensions.Options;

const string DefaultUrl = "http://localhost:5141";

// The Start menu shortcut passes --open: show the page, and start the dashboard first if it isn't running yet.
var openBrowser = args.Contains("--open");

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args.Where(a => a != "--open").ToArray(),
    // Windows starts sign-in programs in its own folder, so a published copy must look for its files next to itself.
    ContentRootPath = Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot")) ? AppContext.BaseDirectory : null
});
if (string.IsNullOrEmpty(builder.Configuration[WebHostDefaults.ServerUrlsKey])) builder.WebHost.UseUrls(DefaultUrl);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.Configure<HealthOptions>(builder.Configuration.GetSection("Health"));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<HealthEvaluator>();

builder.Services.Configure<DataOptions>(builder.Configuration.GetSection("Data"));
builder.Services.AddScoped<SqliteMetricSource>();
builder.Services.AddScoped<SampleMetricSource>();
builder.Services.AddScoped<IMetricSource>(services =>
{
    var data = services.GetRequiredService<IOptions<DataOptions>>().Value;
    var useCollector = data.Source == DataSourceMode.Collector
        || data.Source == DataSourceMode.Auto && File.Exists(data.ExpandedDatabasePath);
    return useCollector
        ? services.GetRequiredService<SqliteMetricSource>()
        : services.GetRequiredService<SampleMetricSource>();
});

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);

app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

try
{
    await app.StartAsync();
}
catch (IOException) when (openBrowser)
{
    // The address is in use, which normally means the dashboard is already running.
    OpenPage();
    return;
}
if (openBrowser) OpenPage();
await app.WaitForShutdownAsync();

void OpenPage()
{
    var url = (builder.Configuration[WebHostDefaults.ServerUrlsKey] ?? DefaultUrl).Split(';')[0];
    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
}
