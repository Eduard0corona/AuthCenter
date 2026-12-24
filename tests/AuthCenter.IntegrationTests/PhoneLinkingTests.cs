using System.Net;
using System.Net.Http.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Constants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AuthCenter.IntegrationTests;

/// <summary>Linking a phone that approves sign-ins: the one-time code, the phone's cookie and how the link ends.</summary>
public sealed class PhoneLinkingTests : IClassFixture<PhoneApprovalFactory>
{
    private const string Devices = "/api/auth/approval-devices";
    private readonly PhoneApprovalFactory _factory;

    public PhoneLinkingTests(PhoneApprovalFactory factory) => _factory = factory;

    [Fact]
    public async Task CreatingACode_RequiresReauthentication()
    {
        var user = await _factory.CreateUserAsync();

        var response = await user.Client.PostAsync($"{Devices}/pairing", null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("REAUTHENTICATION_REQUIRED", await PhoneHttp.ErrorAsync(response));
    }

    [Fact]
    public async Task CreatingACode_WithoutMfa_IsRefused()
    {
        var user = await _factory.CreateUserAsync(mfa: false);
        await user.Client.AddReauthenticationProofAsync(user.Password, "factor.enroll");

        Assert.Equal("MFA_NOT_ENABLED", await PhoneHttp.ErrorAsync(await user.Client.PostAsync($"{Devices}/pairing", null)));
    }

    [Fact]
    public async Task Linking_StoresTheHashAndSetsTheCookie()
    {
        var user = await _factory.CreateUserAsync();
        using var phone = _factory.CreateBrowser();
        var code = await _factory.CreatePairingCodeAsync(user);
        Assert.Matches("^[ABCDEFGHJKMNPQRSTUVWXYZ23456789]{8}$", code);

        var options = await PhoneHttp.DataAsync(await phone.PostAsJsonAsync("/ui-api/device/pairing/options", new BeginPhonePairingRequest { Code = code }));
        Assert.True(options.GetProperty("publicKey").TryGetProperty("challenge", out _));
        var response = await PhoneHttp.CompleteAsync(phone, code, user);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"), value => value.StartsWith(PhoneHttp.CookieName, StringComparison.Ordinal)).ToLowerInvariant();
        Assert.Contains("httponly", cookie);
        Assert.Contains("secure", cookie);
        Assert.Contains("samesite=strict", cookie);
        Assert.Contains("path=/", cookie);
        Assert.Contains("max-age=34560000", cookie);
        Assert.DoesNotContain("domain=", cookie);
        var token = Assert.Single(response.Headers.GetValues("Set-Cookie"), value => value.StartsWith(PhoneHttp.CookieName, StringComparison.Ordinal)).Split('=', 2)[1].Split(';')[0];
        var stored = await _factory.QueryAsync(db => db.UserApprovalDevices.AsNoTracking().SingleAsync(device => device.UserId == user.Id));
        Assert.True(token.Length >= 43);
        Assert.DoesNotContain(token, stored.TokenHash, StringComparison.Ordinal);
        // An intruder's phone leaves a passkey behind, which signs in by itself: the owner has to know.
        Assert.Contains("passkey", Assert.Single(await _factory.MailToAsync(user), mail => mail.ApplicationName == "Phone linked").Secret, StringComparison.Ordinal);
        Assert.True(await _factory.QueryAsync(db => db.AuditLogs.AnyAsync(log => log.UserId == user.Id && log.Action == "PHONE_LINKED")));

        var listed = await PhoneHttp.DataAsync(await user.Client.GetAsync(Devices));
        Assert.True(listed.GetProperty("configured").GetBoolean());
        var device = Assert.Single(listed.GetProperty("devices").EnumerateArray().ToList());
        Assert.Equal("Android", device.GetProperty("name").GetString());
        Assert.True(device.GetProperty("notificationsEnabled").GetBoolean());
        Assert.True(await IsAvailableAsync(user));
    }

    [Fact]
    public async Task ACode_WorksOnce_AndExpires()
    {
        var user = await _factory.CreateUserAsync();
        var code = await _factory.CreatePairingCodeAsync(user);
        using var phone = _factory.CreateBrowser();
        using var other = _factory.CreateBrowser();

        Assert.Equal(HttpStatusCode.OK, (await PhoneHttp.CompleteAsync(phone, $"{code[..4]}-{code[4..]}".ToLowerInvariant(), user)).StatusCode);
        Assert.Equal("INVALID_PAIRING_CODE", await PhoneHttp.ErrorAsync(await PhoneHttp.CompleteAsync(other, code, user)));

        var late = await _factory.CreatePairingCodeAsync(user);
        _factory.Clock.Offset = TimeSpan.FromMinutes(10);
        try
        {
            Assert.Equal("INVALID_PAIRING_CODE", await PhoneHttp.ErrorAsync(await other.PostAsJsonAsync("/ui-api/device/pairing/options", new BeginPhonePairingRequest { Code = late })));
            Assert.Equal("INVALID_PAIRING_CODE", await PhoneHttp.ErrorAsync(await PhoneHttp.CompleteAsync(other, late, user)));
        }
        finally
        {
            _factory.Clock.Offset = TimeSpan.Zero;
        }
    }

    [Fact]
    public async Task AnExistingPasskey_LinksThePhoneWithoutCreatingAnother()
    {
        var user = await _factory.CreateUserAsync();
        var code = await _factory.CreatePairingCodeAsync(user);
        using var phone = _factory.CreateBrowser();

        var options = await PhoneHttp.DataAsync(await phone.PostAsJsonAsync("/ui-api/device/pairing/options", new BeginPhonePairingRequest { Code = code, UseExistingPasskey = true }));
        Assert.Equal("stub", options.GetProperty("publicKey").GetProperty("challenge").GetString());
        var linked = await phone.PostAsJsonAsync("/ui-api/device/pairing/complete", new CompletePhonePairingRequest
        {
            Code = code, UseExistingPasskey = true, CredentialJson = PhoneHttp.Biometrics(user.Id), Name = "Android", Subscription = PhoneHttp.Subscription()
        });

        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Linking_WithoutAValidPasskey_IsRefusedAndRecorded(bool useExisting)
    {
        var user = await _factory.CreateUserAsync();
        var code = await _factory.CreatePairingCodeAsync(user);
        using var phone = _factory.CreateBrowser();

        // Well formed, but no ceremony was started in this browser.
        var response = await phone.PostAsJsonAsync("/ui-api/device/pairing/complete", new CompletePhonePairingRequest
        {
            Code = code, UseExistingPasskey = useExisting, CredentialJson = """{"id":"AA","rawId":"AA","type":"public-key","response":{}}""", Name = "Android", Subscription = PhoneHttp.Subscription()
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(response.Headers.TryGetValues("Set-Cookie", out var cookies) && cookies.Any(value => value.StartsWith(PhoneHttp.CookieName, StringComparison.Ordinal)));
        Assert.True(await _factory.QueryAsync(db => db.AuditLogs.AnyAsync(log => log.UserId == user.Id && log.Action == "PHONE_LINK_FAILED")));
        Assert.False(await _factory.QueryAsync(db => db.UserApprovalDevices.AnyAsync(device => device.UserId == user.Id)));
    }

    [Fact]
    public async Task Linking_WithAnEndpointOutsideTheAllowedHosts_IsRefused()
    {
        var user = await _factory.CreateUserAsync();
        var code = await _factory.CreatePairingCodeAsync(user);
        using var phone = _factory.CreateBrowser();

        Assert.Equal("INVALID_PUSH_SUBSCRIPTION", await PhoneHttp.ErrorAsync(await PhoneHttp.CompleteAsync(phone, code, user, "https://evil.test/push")));
        Assert.Equal(HttpStatusCode.OK, (await PhoneHttp.CompleteAsync(phone, code, user)).StatusCode);
        Assert.Equal("INVALID_PUSH_SUBSCRIPTION", await PhoneHttp.ErrorAsync(await phone.PutAsJsonAsync("/ui-api/device/subscription", PhoneHttp.Subscription("https://evil.test/push"))));
        Assert.Equal("INVALID_PUSH_SUBSCRIPTION", await PhoneHttp.ErrorAsync(await phone.PutAsJsonAsync("/ui-api/device/subscription",
            new PushSubscriptionDto { Endpoint = PhoneHttp.NewEndpoint(), P256dh = "AAAA", Auth = "AAAA" })));
    }

    [Fact]
    public async Task ASixthPhone_IsRefused()
    {
        var user = await _factory.CreateUserAsync();
        for (var count = 0; count < 5; count++)
            (await _factory.LinkPhoneAsync(user)).Dispose();
        await user.Client.AddReauthenticationProofAsync(user.Password, "factor.enroll");

        Assert.Equal("PHONE_LIMIT_REACHED", await PhoneHttp.ErrorAsync(await user.Client.PostAsync($"{Devices}/pairing", null)));
    }

    [Fact]
    public async Task APhoneOfAnotherAccount_IsRefused()
    {
        var owner = await _factory.CreateUserAsync();
        var other = await _factory.CreateUserAsync();
        using var phone = await _factory.LinkPhoneAsync(owner);

        Assert.Equal("PHONE_ALREADY_LINKED", await PhoneHttp.ErrorAsync(await PhoneHttp.CompleteAsync(phone, await _factory.CreatePairingCodeAsync(other), other)));
        Assert.Equal(HttpStatusCode.OK, (await PhoneHttp.CompleteAsync(phone, await _factory.CreatePairingCodeAsync(owner), owner)).StatusCode);
        Assert.Equal(1, await _factory.QueryAsync(db => db.UserApprovalDevices.CountAsync(device => device.UserId == owner.Id)));
    }

    [Fact]
    public async Task AUser_CannotRemoveAnotherUsersPhone()
    {
        var owner = await _factory.CreateUserAsync();
        var other = await _factory.CreateUserAsync();
        using var phone = await _factory.LinkPhoneAsync(owner);
        var id = await _factory.QueryAsync(db => db.UserApprovalDevices.Where(device => device.UserId == owner.Id).Select(device => device.Id).SingleAsync());

        Assert.Equal("PHONE_NOT_FOUND", await PhoneHttp.ErrorAsync(await other.Client.DeleteAsync($"{Devices}/{id}")));
        Assert.Equal(HttpStatusCode.OK, (await owner.Client.DeleteAsync($"{Devices}/{id}")).StatusCode);
        Assert.False(await IsAvailableAsync(owner));
        Assert.True(await _factory.QueryAsync(db => db.AuditLogs.AnyAsync(log => log.UserId == owner.Id && log.Action == "PHONE_UNLINKED")));
    }

    [Fact]
    public async Task ThePhone_RenewsItsSubscriptionAndUnlinksItself()
    {
        var user = await _factory.CreateUserAsync();
        using var phone = await _factory.LinkPhoneAsync(user);
        using var stranger = _factory.CreateBrowser();
        var endpoint = PhoneHttp.NewEndpoint();

        Assert.Equal("PHONE_NOT_LINKED", await PhoneHttp.ErrorAsync(await stranger.PutAsJsonAsync("/ui-api/device/subscription", PhoneHttp.Subscription())));
        Assert.Equal("PHONE_NOT_LINKED", await PhoneHttp.ErrorAsync(await stranger.DeleteAsync("/ui-api/device")));
        Assert.Equal(HttpStatusCode.OK, (await phone.PutAsJsonAsync("/ui-api/device/subscription", PhoneHttp.Subscription(endpoint))).StatusCode);
        Assert.Equal(endpoint, await _factory.QueryAsync(db => db.UserApprovalDevices.Where(device => device.UserId == user.Id).Select(device => device.PushEndpoint).SingleAsync()));

        var removed = await phone.DeleteAsync("/ui-api/device");
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        Assert.Contains(removed.Headers.GetValues("Set-Cookie"), value => value.StartsWith($"{PhoneHttp.CookieName}=;", StringComparison.Ordinal));
        Assert.False(await IsAvailableAsync(user));
    }

    [Fact]
    public async Task DisablingMfa_AdminReset_AndDeletingTheAccount_RemoveThePhones()
    {
        await AssertRemovesPhonesAsync(async user => Assert.Equal(HttpStatusCode.OK, (await user.Client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/auth/mfa")
        {
            Content = JsonContent.Create(new DisableMfaRequest { TotpCode = TestTotp.Code(user.TotpSecret) })
        })).StatusCode));
        await AssertRemovesPhonesAsync(async user => Assert.Equal(HttpStatusCode.OK, (await user.Client.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/auth/account")
        {
            Content = JsonContent.Create(new DeleteAccountRequest { Password = user.Password, ConfirmDeletion = true })
        })).StatusCode));
        await AssertRemovesPhonesAsync(user => InScopeAsync(async services => Assert.True((await services.GetRequiredService<IMfaService>().AdminResetMfaAsync(user.Id)).IsSuccess)));
        await AssertRemovesPhonesAsync(user => InScopeAsync(async services => Assert.True((await services.GetRequiredService<IUserAccessService>().AdminDeleteUserAsync(user.Id)).IsSuccess)));
    }

    private async Task AssertRemovesPhonesAsync(Func<PhoneUser, Task> act)
    {
        var user = await _factory.CreateUserAsync();
        using var phone = await _factory.LinkPhoneAsync(user);

        await act(user);

        Assert.False(await _factory.QueryAsync(db => db.UserApprovalDevices.AnyAsync(device => device.UserId == user.Id)));
    }

    private async Task InScopeAsync(Func<IServiceProvider, Task> act)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        await act(scope.ServiceProvider);
    }

    private async Task<bool> IsAvailableAsync(PhoneUser user)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IApprovalDeviceService>().IsAvailableAsync(user.Id);
    }
}

/// <summary>Without push keys the feature stays off and invisible.</summary>
public sealed class PhoneLinkingNotConfiguredTests : IClassFixture<HttpsAuthCenterFactory>
{
    private readonly HttpsAuthCenterFactory _factory;

    public PhoneLinkingNotConfiguredTests(HttpsAuthCenterFactory factory) => _factory = factory;

    [Fact]
    public async Task ThePortalLearnsItIsOff_AndNoCodeIsCreated()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var devices = scope.ServiceProvider.GetRequiredService<IApprovalDeviceService>();
        var userId = await scope.ServiceProvider.GetRequiredService<AuthCenter.Infrastructure.Persistence.AuthCenterDbContext>().Users.Select(user => user.Id).FirstAsync();

        Assert.False((await devices.GetAllAsync(userId)).Configured);
        Assert.False(await devices.IsAvailableAsync(userId));
        Assert.Equal("PHONE_APPROVAL_NOT_CONFIGURED", (await devices.CreatePairingCodeAsync(userId)).ErrorCode);
    }
}
