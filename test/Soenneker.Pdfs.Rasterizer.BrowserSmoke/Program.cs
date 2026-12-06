using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using Soenneker.Pdfs.Rasterizer.BrowserSmoke;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
await builder.Build().RunAsync();
