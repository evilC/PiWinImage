using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using PiWinImage.Linux;
using PiWinImage.Linux.Components;

var token = Environment.GetEnvironmentVariable("PIWINIMAGE_TOKEN");
if (string.IsNullOrWhiteSpace(token))
{
    Console.Error.WriteLine("PIWINIMAGE_TOKEN is required; start this service from the Windows host.");
    return 1;
}

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
builder.Services.AddRazorComponents();
builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
builder.Services.AddTransient<PrerequisiteReport>();
var app = builder.Build();

bool Matches(string? candidate)
{
    if (candidate is null) return false;
    return CryptographicOperations.FixedTimeEquals(
        Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(candidate));
}

app.Use(async (context, next) =>
{
    var cookieName = $"piwinimage_{context.Connection.LocalPort}";
    if (context.Request.Host.Host != "127.0.0.1")
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    if (context.Request.Path == "/connect" && Matches(context.Request.Query["token"].ToString()))
    {
        context.Response.Cookies.Append(cookieName, token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            IsEssential = true
        });
        context.Response.Redirect("/");
        return;
    }

    if (!Matches(context.Request.Cookies[cookieName]) &&
        !Matches(context.Request.Headers["X-PiWinImage-Token"].ToString()))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }

    await next();
});

app.MapPost("/shutdown", (IHostApplicationLifetime lifetime) =>
{
    lifetime.StopApplication();
    return Results.Ok();
});
app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<App>();

await app.StartAsync();
var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
Console.WriteLine($"PIWINIMAGE_READY:{new Uri(addresses.Addresses.Single()).Port}");
await app.WaitForShutdownAsync();
return 0;
