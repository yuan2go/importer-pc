using Ipc.Fixture;
using Ipc.Platform;

var argsMap = args.Chunk(2).ToDictionary(x => x[0], x => x.Length > 1 ? x[1] : "");
var url = argsMap.GetValueOrDefault("--url", "http://127.0.0.1:18743/");
if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Host != "127.0.0.1" || uri.Scheme != "http" || uri.AbsolutePath != "/") throw new InvalidDataException("SIMULATION fixture binds literal loopback only");
var data = Path.GetFullPath(argsMap.GetValueOrDefault("--data", Path.Combine(WindowsStoragePaths.UserRoot, "SimulationFixture")));
Directory.CreateDirectory(data);
using var lease = new ResourceLease(data, ["fixture"]);
var builder = WebApplication.CreateBuilder(); builder.WebHost.UseUrls(url); builder.Services.ConfigureHttpJsonOptions(o => { o.SerializerOptions.PropertyNamingPolicy = null; o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()); });
var app = builder.Build(); app.Use(async (context, next) => { if (context.Request.ContentLength > (context.Request.Path.StartsWithSegments("/parcel-reference") ? 6000000 : 64000)) { context.Response.StatusCode = 413; return; } await next(context); });
ParcelPeerEndpoints.Map(app, Path.Combine(data, "parcel-peers"));
await app.RunAsync();
