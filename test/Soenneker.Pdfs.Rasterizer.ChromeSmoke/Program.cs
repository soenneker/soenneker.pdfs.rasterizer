using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Playwright;
using Soenneker.Playwrights.Session;

if (args.Length != 1) throw new ArgumentException("Expected the published WebAssembly wwwroot directory.");
var root = Path.GetFullPath(args[0]);
if (!File.Exists(Path.Combine(root, "index.html"))) throw new FileNotFoundException("Missing published index.html.");

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { WebRootPath = root });
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.WebHost.UseUrls("http://127.0.0.1:0");
await using var server = builder.Build();
var types = new FileExtensionContentTypeProvider();
types.Mappings[".wasm"] = "application/wasm";
server.UseDefaultFiles();
server.UseStaticFiles(new StaticFileOptions { ContentTypeProvider = types, ServeUnknownFileTypes = true });
await server.StartAsync();
try
{
    string address = server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>().Addresses.Single();
    using var playwright = await Playwright.CreateAsync();
    await using var browser = await playwright.Chromium.LaunchAsync(new() { Channel = "chrome", Headless = true });
    var context = await browser.NewContextAsync();
    await using var session = new BrowserSession(context, await context.NewPageAsync());
    session.Page.PageError += (_, error) => Console.Error.WriteLine(error);
    await session.Page.GotoAsync(address);
    var output = session.Page.Locator("#result[data-complete]");
    await output.WaitForAsync(new() { State = WaitForSelectorState.Attached, Timeout = 240000 });
    string result = await output.TextContentAsync();
    Console.WriteLine(result);
    return result.StartsWith("PASS ", StringComparison.Ordinal) ? 0 : 1;
}
finally
{
    await server.StopAsync();
}
