using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using PiWinImage.Linux;
using PiWinImage.Linux.Components;

if (!OperatingSystem.IsLinux())
{
    Console.Error.WriteLine("The Linux service must run in WSL.");
    return 1;
}
if (args is ["--backup-job"])
{
    try
    {
        Console.WriteLine("PIWINIMAGE_BACKUP_READY");
        var line = await Console.In.ReadLineAsync() ?? throw new InvalidOperationException("Backup request was not provided.");
        var request = JsonSerializer.Deserialize<BackupRequest>(line)
            ?? throw new InvalidOperationException("Backup request was invalid.");
        var destination = Environment.GetEnvironmentVariable("PIWINIMAGE_BACKUP_DESTINATION")
            ?? throw new InvalidOperationException("Backup destination was not provided.");
        var cancellation = new CancellationTokenSource();
        _ = Task.Run(() => CancelOnInputClosedAsync(cancellation));
        await new BackupWorker(request, destination).RunAsync(cancellation.Token);
        return 0;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
        ArgumentException or System.ComponentModel.Win32Exception or JsonException or OperationCanceledException)
    {
        Console.Error.WriteLine(ex.Message);
        return 1;
    }
}
if (args is ["--restore-job"])
{
    try
    {
        Console.WriteLine("PIWINIMAGE_RESTORE_READY");
        var line = await Console.In.ReadLineAsync() ?? throw new InvalidOperationException("Restore request was not provided.");
        var request = JsonSerializer.Deserialize<RestoreRequest>(line)
            ?? throw new InvalidOperationException("Restore request was invalid.");
        var source = Environment.GetEnvironmentVariable("PIWINIMAGE_RESTORE_SOURCE")
            ?? throw new InvalidOperationException("Restore source was not provided.");
        var cancellation = new CancellationTokenSource();
        var permission = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            try
            {
                string? command;
                while ((command = await Console.In.ReadLineAsync()) is not null)
                    if (command == "continue") permission.TrySetResult();
                cancellation.Cancel();
            }
            catch (IOException) { cancellation.Cancel(); }
        });
        await new RestoreWorker(request, source).RunAsync(
            cancellationToken => permission.Task.WaitAsync(cancellationToken), cancellation.Token);
        return 0;
    }
    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or
        ArgumentException or System.ComponentModel.Win32Exception or JsonException or OperationCanceledException)
    {
        Console.Error.WriteLine(ex.Message);
        return 1;
    }
}
var token = Environment.GetEnvironmentVariable("PIWINIMAGE_TOKEN");
if (string.IsNullOrWhiteSpace(token))
{
    Console.Error.WriteLine("PIWINIMAGE_TOKEN is required; start this service from the Windows host.");
    return 1;
}
if (args is ["--start-service"])
{
    await ServiceInstance.StartServiceAsync(CancellationToken.None);
    return 1;
}
if (args is not ["--serve", var startupLock, var runningLock])
{
    Console.Error.WriteLine("Start the Linux service from the Windows host.");
    return 1;
}
using var instance = ServiceInstance.AcceptInheritedLocks(startupLock, runningLock);

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory
});
builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
builder.Services.AddRazorComponents();
builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
builder.Services.AddTransient<PrerequisiteReport>();
builder.Services.AddSingleton<CardInspection>();
builder.Services.AddSingleton<RestorePreview>();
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
        var view = context.Request.Query["view"].ToString();
        var destination = view switch
        {
            "prerequisites" => "/prerequisites",
            "restore" => "/restore",
            _ => "/"
        };
        context.Response.Redirect(destination);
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
app.MapGet("/api/usb-devices", (HttpContext context, CardInspection inspection) =>
{
    if (!Matches(context.Request.Headers["X-PiWinImage-Token"].ToString())) return Results.Unauthorized();
    try { return Results.Ok(inspection.GetUsbDevices()); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return Results.Problem(ex.Message, statusCode: StatusCodes.Status500InternalServerError);
    }
});
app.MapPost("/api/card/clear", (HttpContext context, CardInspection inspection) =>
{
    if (!Matches(context.Request.Headers["X-PiWinImage-Token"].ToString())) return Results.Unauthorized();
    inspection.Clear();
    return Results.Ok();
});
app.MapPut("/api/restore/preview", (HttpContext context, RestorePreview preview, UpdateRestorePreviewRequest request) =>
{
    if (!Matches(context.Request.Headers["X-PiWinImage-Token"].ToString())) return Results.Unauthorized();
    if (string.IsNullOrWhiteSpace(request.Path) || !Path.IsPathFullyQualified(request.Path))
        return Results.Problem("An absolute Linux backup folder path is required.", statusCode: StatusCodes.Status400BadRequest);
    preview.Inspect(request.Path);
    return Results.NoContent();
});
app.MapPost("/api/card/publish", (HttpContext context, CardInspection inspection) =>
{
    if (!Matches(context.Request.Headers["X-PiWinImage-Token"].ToString())) return Results.Unauthorized();
    try { inspection.Publish(); }
    catch (InvalidOperationException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict); }
    return Results.Ok();
});
app.MapPost("/api/card/inspect", async (HttpContext context, CardInspection inspection, CardInspectionRequest request) =>
{
    if (!Matches(context.Request.Headers["X-PiWinImage-Token"].ToString())) return Results.Unauthorized();
    try
    {
        var result = await inspection.InspectAsync(request, context.RequestAborted);
        return Results.Ok(result);
    }
    catch (ArgumentException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
        System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
    {
        return Results.Problem(ex.Message, statusCode: StatusCodes.Status500InternalServerError);
    }
});
app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<App>();

await app.StartAsync();
_ = WatchHostAsync(app.Lifetime);
var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
Console.WriteLine($"PIWINIMAGE_PROCESS:{Environment.ProcessId}");
Console.WriteLine($"PIWINIMAGE_READY:{new Uri(addresses.Addresses.Single()).Port}");
await app.WaitForShutdownAsync();
return 0;

static async Task WatchHostAsync(IHostApplicationLifetime lifetime)
{
    try
    {
        var buffer = new byte[1];
        using var input = Console.OpenStandardInput();
        while (await input.ReadAsync(buffer, lifetime.ApplicationStopping) != 0) { }
    }
    catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
    {
        return;
    }
    catch (IOException ex)
    {
        Console.Error.WriteLine($"Lost the Windows host connection: {ex.Message}");
    }
    if (!lifetime.ApplicationStopping.IsCancellationRequested) lifetime.StopApplication();
}

static async Task CancelOnInputClosedAsync(CancellationTokenSource cancellation)
{
    try
    {
        var buffer = new char[1];
        while (await Console.In.ReadAsync(buffer) != 0) { }
        cancellation.Cancel();
    }
    catch (IOException)
    {
        cancellation.Cancel();
    }
}
