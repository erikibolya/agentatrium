using AgentAtrium.Core.Domain;
using AgentAtrium.Core.Security;
using AgentAtrium.Infrastructure.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentAtrium.Tests.Database;

[Collection(DatabaseCollection.Name)]
public sealed class AccountManagerTests(PostgresFixture fixture) : DatabaseTestBase(fixture)
{
    private const string Password = "Atrium-Valid-Password-1!";
    private const string NewPassword = "Atrium-New-Password-2!";

    [Fact]
    public async Task Register_HashesPasswordAndCreatesANormalUser()
    {
        var manager = CreateManager();
        var result = await manager.RegisterAsync("Ada Lovelace", "Ada@Example.COM", Password, Password);

        Assert.Equal(RegistrationStatus.Success, result.Status);
        Assert.NotNull(result.Account);

        await using var db = Database.CreateDbContext();
        var stored = await db.Accounts.AsNoTracking().SingleAsync();
        Assert.Equal("Ada Lovelace", stored.DisplayName);
        Assert.Equal("Ada@Example.COM", stored.Email);
        Assert.Equal("ada@example.com", stored.NormalizedEmail);
        Assert.Equal(AccountRole.User, stored.Role);
        Assert.False(stored.IsBootstrapAdmin);
        Assert.NotEqual(Password, stored.PasswordHash);
        Assert.True(stored.PasswordHash.Length > 40);
        Assert.NotEmpty(stored.SecurityStamp);
    }

    [Fact]
    public async Task Register_RejectsDuplicateNormalizedEmailAndWeakPasswords()
    {
        var manager = CreateManager();
        var first = await manager.RegisterAsync("Ada", "ada@example.com", Password, Password);
        Assert.Equal(RegistrationStatus.Success, first.Status);

        var duplicate = await manager.RegisterAsync(
            "Another Ada",
            "ADA@EXAMPLE.COM",
            Password,
            Password);
        Assert.Equal(RegistrationStatus.DuplicateEmail, duplicate.Status);

        var weak = await manager.RegisterAsync(
            "Weak",
            "weak@example.com",
            "Short1!",
            "Short1!");
        Assert.Equal(RegistrationStatus.ValidationFailed, weak.Status);
        Assert.Contains(weak.Errors, error => error.Field == "password");

        await using var db = Database.CreateDbContext();
        Assert.Equal(1, await db.Accounts.CountAsync());
    }

    [Fact]
    public async Task Authenticate_LocksTheAccountAfterRepeatedFailures()
    {
        var manager = CreateManager();
        var registered = await manager.RegisterAsync("Lock Me", "lock@example.com", Password, Password);
        Assert.Equal(RegistrationStatus.Success, registered.Status);

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var failed = await manager.AuthenticateAsync("lock@example.com", "Wrong-Password-9!");
            Assert.Equal(AuthenticationStatus.InvalidCredentials, failed.Status);
        }

        var locked = await manager.AuthenticateAsync("lock@example.com", Password);
        Assert.Equal(AuthenticationStatus.LockedOut, locked.Status);

        await using var db = Database.CreateDbContext();
        var stored = await db.Accounts.AsNoTracking().SingleAsync();
        Assert.NotNull(stored.LockoutEnd);
        Assert.True(stored.LockoutEnd > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Authenticate_ReturnsTheSameStatusForAnUnknownEmailAndAWrongPassword()
    {
        var manager = CreateManager();
        await manager.RegisterAsync("Known", "known@example.com", Password, Password);

        var unknown = await manager.AuthenticateAsync("missing@example.com", Password);
        var wrong = await manager.AuthenticateAsync("known@example.com", "Wrong-Password-9!");

        Assert.Equal(AuthenticationStatus.InvalidCredentials, unknown.Status);
        Assert.Equal(AuthenticationStatus.InvalidCredentials, wrong.Status);
        Assert.Null(unknown.Account);
        Assert.Null(wrong.Account);
    }

    [Fact]
    public async Task ChangePassword_RotatesTheStampAndReplacesTheOldPassword()
    {
        var manager = CreateManager();
        var registered = await manager.RegisterAsync("Katherine", "katherine@example.com", Password, Password);
        var before = registered.Account!;

        var changed = await manager.ChangePasswordAsync(
            before.Id,
            Password,
            NewPassword,
            NewPassword);
        Assert.Equal(PasswordChangeStatus.Success, changed.Status);

        await using (var db = Database.CreateDbContext())
        {
            var stored = await db.Accounts.AsNoTracking().SingleAsync();
            Assert.NotEqual(before.SecurityStamp, stored.SecurityStamp);
            Assert.NotNull(stored.PasswordChangedAt);
            Assert.NotEqual(Password, stored.PasswordHash);
        }

        var old = await manager.AuthenticateAsync("katherine@example.com", Password);
        Assert.Equal(AuthenticationStatus.InvalidCredentials, old.Status);

        var current = await manager.AuthenticateAsync("katherine@example.com", NewPassword);
        Assert.Equal(AuthenticationStatus.Success, current.Status);
    }

    [Fact]
    public async Task RotateSecurityStamp_InvalidatesEveryExistingCookieStamp()
    {
        var manager = CreateManager();
        var registered = await manager.RegisterAsync("Stamp", "stamp@example.com", Password, Password);
        var before = registered.Account!;

        Assert.True(await manager.RotateSecurityStampAsync(before.Id));

        var after = await manager.FindByIdAsync(before.Id);
        Assert.NotNull(after);
        Assert.NotEqual(before.SecurityStamp, after!.SecurityStamp);
    }

    private AccountManager CreateManager()
    {
        var options = Options.Create(new AtriumSecurityOptions
        {
            MaxFailedAccessAttempts = 5,
            LockoutMinutes = 15
        });

        return new AccountManager(
            Database.CreateFactory(),
            new PasswordHasher<Account>(),
            TimeProvider.System,
            options);
    }
}
