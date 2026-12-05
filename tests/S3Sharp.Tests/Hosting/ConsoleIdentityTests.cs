using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using S3Sharp.Hosting;
using S3Sharp.Hosting.Console;
using S3Sharp.Storage.Metadata;
using Xunit;

namespace S3Sharp.Tests.Hosting;

public sealed class ConsoleIdentityTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "s3sharp-consoleidentity-" + Guid.NewGuid().ToString("N"));

    private readonly MetadataDatabase _database;
    private readonly MetadataStore _store;
    private readonly MetadataCredentialStore _credentials;

    public ConsoleIdentityTests()
    {
        _database = new MetadataDatabase(Path.Combine(_directory, "metadata.db"));
        _database.Migrate();
        _store = new MetadataStore(
            _database,
            new MetaWriterOptions { CoalescingWindow = TimeSpan.FromMilliseconds(1) });
        _credentials = new MetadataCredentialStore(_store, TimeProvider.System);
    }

    public void Dispose()
    {
        _store.DisposeAsync().AsTask().GetAwaiter().GetResult();

        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(_directory))
                {
                    Directory.Delete(_directory, recursive: true);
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

    [Theory]
    [InlineData(ConsoleRole.ReadOnly, ConsoleRole.ReadOnly, true)]
    [InlineData(ConsoleRole.ReadOnly, ConsoleRole.Auditor, false)]
    [InlineData(ConsoleRole.ReadOnly, ConsoleRole.Operator, false)]
    [InlineData(ConsoleRole.ReadOnly, ConsoleRole.Admin, false)]
    [InlineData(ConsoleRole.Auditor, ConsoleRole.ReadOnly, true)]
    [InlineData(ConsoleRole.Auditor, ConsoleRole.Auditor, true)]
    [InlineData(ConsoleRole.Auditor, ConsoleRole.Operator, false)]
    [InlineData(ConsoleRole.Auditor, ConsoleRole.Admin, false)]
    [InlineData(ConsoleRole.Operator, ConsoleRole.ReadOnly, true)]
    [InlineData(ConsoleRole.Operator, ConsoleRole.Auditor, false)]
    [InlineData(ConsoleRole.Operator, ConsoleRole.Operator, true)]
    [InlineData(ConsoleRole.Operator, ConsoleRole.Admin, false)]
    [InlineData(ConsoleRole.Admin, ConsoleRole.ReadOnly, true)]
    [InlineData(ConsoleRole.Admin, ConsoleRole.Auditor, true)]
    [InlineData(ConsoleRole.Admin, ConsoleRole.Operator, true)]
    [InlineData(ConsoleRole.Admin, ConsoleRole.Admin, true)]
    public void RoleHierarchy_AdminHoldsEveryCapability(
        ConsoleRole actual,
        ConsoleRole required,
        bool expected) => Assert.Equal(expected, actual.Allows(required));

    [Fact]
    public async Task ClaimsAccessor_MapsNameRoleAndSource()
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                new[]
                {
                    new Claim(ConsoleClaimTypes.Name, "alice"),
                    new Claim(ConsoleClaimTypes.Role, "operator"),
                    new Claim(ConsoleClaimTypes.Source, ConsoleAuthSources.Config),
                },
                authenticationType: "test")),
        };

        var user = await new ClaimsConsoleUserAccessor().ResolveAsync(context);

        Assert.NotNull(user);
        Assert.Equal("alice", user!.Name);
        Assert.Equal(ConsoleRole.Operator, user.Role);
        Assert.Equal(ConsoleAuthSources.Config, user.AuthSource);
    }

    [Fact]
    public async Task ClaimsAccessor_WithoutRoleClaim_IsAnonymous()
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(ConsoleClaimTypes.Name, "alice") },
                authenticationType: "test")),
        };

        Assert.Null(await new ClaimsConsoleUserAccessor().ResolveAsync(context));
    }

    [Fact]
    public async Task ClaimsAccessor_WithUnknownRole_IsAnonymous()
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                new[]
                {
                    new Claim(ConsoleClaimTypes.Name, "alice"),
                    new Claim(ConsoleClaimTypes.Role, "superuser"),
                },
                authenticationType: "test")),
        };

        Assert.Null(await new ClaimsConsoleUserAccessor().ResolveAsync(context));
    }

    [Fact]
    public async Task AnonymousAccessor_NeverAuthorizes()
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(ConsoleClaimTypes.Name, "alice"), new Claim(ConsoleClaimTypes.Role, "admin") },
                authenticationType: "test")),
        };

        Assert.Null(await new AnonymousConsoleUserAccessor().ResolveAsync(context));
    }

    [Fact]
    public async Task CredentialStore_CreatesListsFindsAndDeletesKeys()
    {
        var created = await _credentials.CreateAccessKeyAsync("  ci key  ", expiresAtMs: null);

        Assert.StartsWith("AKIA", created.AccessKeyId, StringComparison.Ordinal);
        Assert.Equal(20, created.AccessKeyId.Length);
        Assert.Equal(40, created.SecretAccessKey.Length);
        Assert.False(created.IsRoot);
        Assert.Equal(AccessKeyStatus.Enabled, created.Status);
        Assert.Equal("ci key", created.Description);

        var listed = await _credentials.ListAccessKeysAsync();
        Assert.Contains(listed, key => key.AccessKeyId == created.AccessKeyId);

        var found = await _credentials.FindAccessKeyAsync(created.AccessKeyId);
        Assert.NotNull(found);
        Assert.Equal(created.SecretAccessKey, found!.SecretAccessKey);

        await _credentials.DeleteAccessKeyAsync(created.AccessKeyId);
        Assert.Null(await _credentials.FindAccessKeyAsync(created.AccessKeyId));
    }

    [Fact]
    public void Options_KeepTheConsoleDefaults()
    {
        var options = new S3SharpOptions();

        Assert.Equal("/api/console", options.ConsolePath);
        Assert.Empty(options.ConsoleUsers);
        Assert.Equal(8, options.ConsoleSessionHours);
    }
}
