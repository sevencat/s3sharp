using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using S3Sharp.Hosting;
using S3Sharp.Hosting.Console;
using S3Sharp.Storage.Metadata;
using Xunit;

namespace S3Sharp.Tests.Hosting;

/// <summary>
/// Drives the M5d standalone sign-in flow over a real Kestrel port: cookie
/// sessions, CSRF enforcement, lockout, audit rows, and the guarantee that
/// rotating the configured password invalidates every cookie already issued.
/// </summary>
public sealed class ConsoleAuthTests : IAsyncLifetime
{
    private const string Admin = "admin";
    private const string Lockout = "lockout";
    private const string Mistake = "mistake";
    private const string Password = "correct horse battery staple";

    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-m5d-" + Guid.NewGuid().ToString("N"));

    private readonly List<RunningHost> _hosts = new();
    private RunningHost _standalone = null!;
    private RunningHost _unconfigured = null!;

    public async Task InitializeAsync()
    {
        _standalone = await StartAsync(
            Path.Combine(_directory, "standalone"),
            (Admin, Password),
            (Lockout, Password),
            (Mistake, Password));

        _unconfigured = await StartAsync(Path.Combine(_directory, "unconfigured"));
    }

    public async Task DisposeAsync()
    {
        for (var i = _hosts.Count - 1; i >= 0; i--)
        {
            await _hosts[i].DisposeAsync();
        }

        DeleteDirectory(_directory);
    }

    [Fact]
    public async Task WrongPassword_IsRejectedWithInvalidCredentials()
    {
        using var response = await LoginAsync(_standalone, Mistake, "not the password");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("invalid_credentials", await ReadCodeAsync(response));
        Assert.DoesNotContain(
            SetCookies(response),
            value => value.Contains(ConsoleAuthenticationDefaults.CookieName + "=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FiveFailures_LockThePairOut()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            using var response = await LoginAsync(_standalone, Lockout, "wrong");
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        using var locked = await LoginAsync(_standalone, Lockout, "wrong");

        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        Assert.Equal("too_many_requests", await ReadCodeAsync(locked));
        Assert.True(locked.Headers.TryGetValues("Retry-After", out var retry));
        Assert.True(int.Parse(Assert.Single(retry!), System.Globalization.CultureInfo.InvariantCulture) > 0);
    }

    [Fact]
    public async Task CorrectLogin_IssuesASessionAndCsrfToken()
    {
        using var login = await LoginAsync(_standalone, Admin, Password);

        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var loginBody = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        Assert.Equal(Admin, loginBody.RootElement.GetProperty("name").GetString());
        Assert.Equal("admin", loginBody.RootElement.GetProperty("role").GetString());

        var setCookies = SetCookies(login);
        Assert.Contains(
            setCookies,
            value => value.StartsWith(ConsoleAuthenticationDefaults.CookieName + "=", StringComparison.Ordinal)
                && value.Contains("httponly", StringComparison.OrdinalIgnoreCase)
                && value.Contains(
                    "path=" + ConsoleAuthenticationDefaults.NormalizePath("/api/console"),
                    StringComparison.OrdinalIgnoreCase));

        // The console SPA is served from /s3/admin, a sibling of the API mount,
        // so the double-submit cookie must be readable there and still travel to
        // /api/console. Scoping it to the API path would leave the UI unable to
        // mirror the token and every write would fail with csrf_token_missing.
        var csrfCookie = Assert.Single(
            setCookies,
            value => value.StartsWith(
                ConsoleAuthenticationDefaults.CsrfCookieName + "=",
                StringComparison.Ordinal));
        Assert.False(csrfCookie.Contains("httponly", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("path=/;", csrfCookie, StringComparison.OrdinalIgnoreCase);

        using var session = await _standalone.Http.GetAsync("api/console/session");

        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        using var sessionBody = JsonDocument.Parse(await session.Content.ReadAsStringAsync());
        Assert.Equal(Admin, sessionBody.RootElement.GetProperty("name").GetString());
        Assert.Equal("admin", sessionBody.RootElement.GetProperty("role").GetString());
        Assert.Equal("config", sessionBody.RootElement.GetProperty("authSource").GetString());

        var csrfToken = sessionBody.RootElement.GetProperty("csrfToken").GetString();
        Assert.False(string.IsNullOrWhiteSpace(csrfToken));
        Assert.Equal(csrfToken, ReadCookie(_standalone, ConsoleAuthenticationDefaults.CsrfCookieName));
    }

    [Fact]
    public async Task UnsafeRequestWithoutCsrfHeader_IsForbidden()
    {
        using var login = await LoginAsync(_standalone, Admin, Password);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Post, "api/console/auth/logout");
        using var response = await _standalone.Http.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("csrf_token_missing", await ReadCodeAsync(response));
    }

    [Fact]
    public async Task Logout_ClearsTheSessionAndTheCsrfToken()
    {
        using var login = await LoginAsync(_standalone, Admin, Password);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Post, "api/console/auth/logout");
        request.Headers.Add(
            ConsoleAuthenticationDefaults.CsrfHeaderName,
            ReadCookie(_standalone, ConsoleAuthenticationDefaults.CsrfCookieName));
        using var logout = await _standalone.Http.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.Empty(await logout.Content.ReadAsStringAsync());
        Assert.Empty(ReadCookie(_standalone, ConsoleAuthenticationDefaults.CsrfCookieName));

        using var session = await _standalone.Http.GetAsync("api/console/session");
        Assert.Equal(HttpStatusCode.Unauthorized, session.StatusCode);
        Assert.Equal("unauthorized", await ReadCodeAsync(session));
    }

    [Fact]
    public async Task ChangedPassword_InvalidatesTheOldCookie()
    {
        var directory = Path.Combine(_directory, "rotated");

        string cookieValue;
        var first = await StartAsync(directory, (Admin, Password));
        try
        {
            using var login = await LoginAsync(first, Admin, Password);
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            cookieValue = ReadCookie(first, ConsoleAuthenticationDefaults.CookieName);
            Assert.False(string.IsNullOrEmpty(cookieValue));
        }
        finally
        {
            await first.DisposeAsync();
        }

        var second = await StartAsync(directory, (Admin, "a completely different password"));
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/console/session");
        request.Headers.TryAddWithoutValidation(
            "Cookie",
            ConsoleAuthenticationDefaults.CookieName + "=" + cookieValue);
        using var session = await second.Http.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, session.StatusCode);

        using var fresh = await LoginAsync(second, Admin, "a completely different password");
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
    }

    [Fact]
    public async Task LoginWithoutConfiguredUsers_IsNotConfigured()
    {
        using var response = await LoginAsync(_unconfigured, Admin, Password);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("console_not_configured", await ReadCodeAsync(response));
    }

    [Fact]
    public async Task FailedAndSuccessfulLogins_AreAudited()
    {
        using var failed = await LoginAsync(_standalone, Mistake, "wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, failed.StatusCode);

        using var login = await LoginAsync(_standalone, Admin, Password);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);

        var events = await _standalone.Store.ListAuditEventsAsync(
            0,
            DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds());

        Assert.Contains(events, e => e.Action == "console.login.failed" && e.Actor == Mistake);
        Assert.Contains(events, e => e.Action == "console.login" && e.Actor == Admin);
    }

    private async Task<RunningHost> StartAsync(
        string directory,
        params (string Name, string Password)[] users)
    {
        Directory.CreateDirectory(directory);
        var database = new MetadataDatabase(Path.Combine(directory, "metadata.db"));
        database.Migrate();
        var store = new MetadataStore(
            database,
            new MetaWriterOptions { CoalescingWindow = TimeSpan.FromMilliseconds(1) });

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IMetadataStore>(store);
        builder.Services.AddS3Sharp(options =>
        {
            options.ConsoleLoginFailureDelay = TimeSpan.Zero;

            foreach (var (name, password) in users)
            {
                options.ConsoleUsers.Add(
                    new ConsoleUserOptions { Name = name, Password = password, Role = ConsoleRole.Admin });
            }
        });

        var app = builder.Build();
        app.UseS3Sharp();
        await app.StartAsync();

        var addresses = app.Services
            .GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()?
            .Addresses;

        Assert.False(
            addresses is null || addresses.Count == 0,
            "Kestrel did not report the address it bound.");

        var baseAddress = new Uri(addresses!.First().TrimEnd('/') + "/");
        var handler = new HttpClientHandler
        {
            CookieContainer = new CookieContainer(),
            UseCookies = true,
        };
        var http = new HttpClient(handler) { BaseAddress = baseAddress };

        var host = new RunningHost(app, http, handler, store, baseAddress);
        _hosts.Add(host);
        return host;
    }

    private static Task<HttpResponseMessage> LoginAsync(RunningHost host, string userName, string password)
    {
        var content = new StringContent(
            JsonSerializer.Serialize(new { userName, password }),
            Encoding.UTF8,
            "application/json");
        return host.Http.PostAsync("api/console/auth/login", content);
    }

    // The cookie path is the console mount point, so a container lookup must use
    // a URI inside it; GetCookies("/") filters the cookies out.
    private static string ReadCookie(RunningHost host, string name) =>
        host.Handler.CookieContainer
            .GetCookies(new Uri(host.BaseAddress, "api/console/"))[name]?.Value ?? string.Empty;

    private static string[] SetCookies(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToArray() : [];

    private static async Task<string?> ReadCodeAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("code").GetString();
    }

    private static void DeleteDirectory(string directory)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }

                return;
            }
            catch (IOException)
            {
                Thread.Sleep(20);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(20);
            }
        }
    }

    private sealed class RunningHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _http;
        private bool _disposed;

        public RunningHost(
            WebApplication app,
            HttpClient http,
            HttpClientHandler handler,
            MetadataStore store,
            Uri baseAddress)
        {
            _app = app;
            _http = http;
            Handler = handler;
            Store = store;
            BaseAddress = baseAddress;
        }

        public HttpClient Http => _http;

        public HttpClientHandler Handler { get; }

        public MetadataStore Store { get; }

        public Uri BaseAddress { get; }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            _http.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
            await Store.DisposeAsync();
        }
    }
}
