using System.Globalization;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using S3Sharp.Hosting;
using S3Sharp.Hosting.Console;

var builder = WebApplication.CreateBuilder(args);

// A .env next to the project or the executable is the standalone host's
// configuration file. Variables already present in the process win over it, so
// containers and CI can keep injecting plain environment variables.
var envFile = DotEnvFile.Load(builder.Environment.ContentRootPath, Directory.GetCurrentDirectory());

var storage = new S3SharpStorageOptions();
builder.Configuration.GetSection("S3Sharp:Storage").Bind(storage);
storage.DataDirectory = ReadEnvironment("S3SHARP_DATA_DIR") ?? storage.DataDirectory;
storage.BootstrapAccessKeyId = ReadEnvironment("S3SHARP_ACCESS_KEY_ID") ?? storage.BootstrapAccessKeyId;
storage.BootstrapSecretAccessKey =
    ReadEnvironment("S3SHARP_SECRET_ACCESS_KEY") ?? storage.BootstrapSecretAccessKey;

var consoleUser = ReadEnvironment("S3SHARP_CONSOLE_USER");
var consolePassword = ReadEnvironment("S3SHARP_CONSOLE_PASSWORD");

var port = ReadEnvironment("S3SHARP_PORT");
if (port is not null)
{
    if (!int.TryParse(port, NumberStyles.Integer, CultureInfo.InvariantCulture, out var listenPort)
        || listenPort is < 1 or > 65535)
    {
        throw new InvalidOperationException(
            $"S3SHARP_PORT must be a whole number between 1 and 65535, but was '{port}'.");
    }

    // An explicit port means "serve S3 here", so every interface is bound
    // instead of the localhost-only ASP.NET default.
    builder.WebHost.UseUrls($"http://0.0.0.0:{listenPort.ToString(CultureInfo.InvariantCulture)}");
}

builder.Services.AddS3Sharp(options =>
{
    if (consoleUser is not null && consolePassword is not null)
    {
        options.ConsoleUsers.Add(
            new ConsoleUserOptions { Name = consoleUser, Password = consolePassword, Role = ConsoleRole.Admin });
    }
});
builder.Services.AddS3SharpStorage(storage);

var app = builder.Build();

var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("S3Sharp.Host");
if (envFile is not null)
{
    logger.LogInformation("Loaded environment file {EnvFile}", envFile);
}

logger.LogInformation("S3Sharp data directory: {DataDirectory}", Path.GetFullPath(storage.DataDirectory));
logger.LogInformation("S3Sharp metadata database: {MetadataPath}", storage.MetadataFilePath);

if (consoleUser is null || consolePassword is null)
{
    logger.LogWarning(
        "Console sign-in is disabled: set S3SHARP_CONSOLE_USER and S3SHARP_CONSOLE_PASSWORD "
        + "(environment or .env) to seed an administrator.");
}

app.Lifetime.ApplicationStarted.Register(() =>
{
    var addresses = app.Services
        .GetRequiredService<IServer>()
        .Features.Get<IServerAddressesFeature>()?
        .Addresses;

    logger.LogInformation(
        "S3Sharp listening on {Addresses}",
        addresses is null ? "(unknown)" : string.Join(", ", addresses));
});

app.UseS3Sharp();

app.Run();

static string? ReadEnvironment(string name)
{
    var value = Environment.GetEnvironmentVariable(name);
    return string.IsNullOrWhiteSpace(value) ? null : value;
}
