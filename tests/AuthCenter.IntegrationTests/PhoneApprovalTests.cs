using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AuthCenter.IntegrationTests;

/// <summary>Finishing a sign-in from a linked phone: the number, the fingerprint and everything that must stop it.</summary>
public sealed class PhoneApprovalTests : IClassFixture<PhoneApprovalFactory>
{
    private readonly PhoneApprovalFactory _factory;

    public PhoneApprovalTests(PhoneApprovalFactory factory) => _factory = factory;

    [Fact]
    public async Task Approving_SignsIn()
    {
        var user = await _factory.CreateUserAsync();
        using var phone = await _factory.LinkPhoneAsync(user);
        using var browser = _factory.CreateBrowser();
        var pending = await PasswordAsync(browser, user);
        var number = await StartAsync(browser, pending);
        Assert.InRange(number, 10, 99);
        Assert.Equal("pending", await StatusAsync(browser, pending));

        var state = await PhoneHttp.DataAsync(await phone.GetAsync("/ui-api/device"));
        Assert.True(state.GetProperty("linked").GetBoolean());
        Assert.Equal(user.Email, state.GetProperty("email").GetString());
        var request = state.GetProperty("request");
        Assert.False(string.IsNullOrEmpty(request.GetProperty("applicationName").GetString()));
        Assert.InRange(request.GetProperty("expiresIn").GetInt32(), 100, 120);
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(phone, user, request.GetProperty("id").GetGuid(), number)).StatusCode);

        Assert.Equal("approved", await StatusAsync(browser, pending));
        Assert.Equal(HttpStatusCode.OK, (await RedeemAsync(browser, pending)).StatusCode);
        var session = await _factory.QueryAsync(db => db.RefreshTokens.AsNoTracking().Where(token => token.UserId == user.Id).OrderByDescending(token => token.CreatedAt).FirstAsync());
        Assert.Equal("pwd mca mfa", session.AuthenticationMethods);
        // Never phishing resistant: an application that requires a passkey keeps requiring it.
        Assert.Equal((int)AuthenticationAssuranceLevel.Mfa, session.AssuranceLevel);
        Assert.True(await AuditedAsync(user, "MFA_PHONE_APPROVAL_SENT"));
        Assert.True(await AuditedAsync(user, "MFA_PHONE_APPROVAL_APPROVED"));
        Assert.NotNull(await _factory.QueryAsync(db => db.UserApprovalDevices.Where(device => device.UserId == user.Id).Select(device => device.LastUsedAt).SingleAsync()));

        using var again = _factory.CreateBrowser();
        Assert.Equal("TOKEN_ALREADY_USED", await PhoneHttp.ErrorAsync(await RedeemAsync(again, pending)));
    }

    [Fact]
    public async Task TheNumber_IsNotSentToThePhone()
    {
        var user = await _factory.CreateUserAsync();
        using var phone = await _factory.LinkPhoneAsync(user);
        var endpoint = await EndpointAsync(user);
        using var browser = _factory.CreateBrowser();

        await StartAsync(browser, await PasswordAsync(browser, user));

        var sent = Assert.Single(_factory.Push.Sent, item => item.Target.Endpoint == endpoint);
        using var payload = JsonDocument.Parse(sent.Payload);
        Assert.Equal(["application"], payload.RootElement.EnumerateObject().Select(property => property.Name));
        var state = await PhoneHttp.DataAsync(await phone.GetAsync("/ui-api/device"));
        Assert.Equal(
            ["applicationName", "createdAt", "expiresIn", "id", "ipAddress", "userAgent"],
            state.GetProperty("request").EnumerateObject().Select(property => property.Name).Order());
    }

    [Fact]
    public async Task RedeemingWithoutAnApproval_IsRefused()
    {
        var user = await _factory.CreateUserAsync();
        using var phone = await _factory.LinkPhoneAsync(user);
        using var browser = _factory.CreateBrowser();
        var pending = await PasswordAsync(browser, user);

        Assert.Equal("INVALID_MFA_CODE", await PhoneHttp.ErrorAsync(await RedeemAsync(browser, pending)));
        await StartAsync(browser, pending);
        Assert.Equal("INVALID_MFA_CODE", await PhoneHttp.ErrorAsync(await RedeemAsync(browser, pending)));
        Assert.Equal("INVALID_MFA_TOKEN", await PhoneHttp.ErrorAsync(await PostAsync(browser, "/ui-api/session/mfa/approval", new { mfaPendingToken = "nonsense" })));
    }

    [Fact]
    public async Task AnotherSignInOfTheSameUser_CannotRedeemTheApproval()
    {
        var user = await _factory.CreateUserAsync();
        using var phone = await _factory.LinkPhoneAsync(user);
        using var browser = _factory.CreateBrowser();
        using var attacker = _factory.CreateBrowser();
        var stolen = await PasswordAsync(attacker, user);
        var pending = await PasswordAsync(browser, user);
        var number = await StartAsync(browser, pending);
        await ApproveAsync(phone, user, await RequestIdAsync(phone), number);

        Assert.Equal("INVALID_MFA_CODE", await PhoneHttp.ErrorAsync(await RedeemAsync(attacker, stolen)));
        Assert.Equal(HttpStatusCode.OK, (await RedeemAsync(browser, pending)).StatusCode);
    }

    [Fact]
    public async Task APhoneOfAnotherUser_CannotApproveNorDeny()
    {
        var user = await _factory.CreateUserAsync();
        var stranger = await _factory.CreateUserAsync();
        using var phone = await _factory.LinkPhoneAsync(user);
        using var other = await _factory.LinkPhoneAsync(stranger);
        using var unlinked = _factory.CreateBrowser();
        using var browser = _factory.CreateBrowser();
        var pending = await PasswordAsync(browser, user);
        var number = await StartAsync(browser, pending);
        var requestId = await RequestIdAsync(phone);

        Assert.Equal("PHONE_REQUEST_EXPIRED", await PhoneHttp.ErrorAsync(await ApproveAsync(other, stranger, requestId, number)));
        Assert.Equal("PHONE_REQUEST_EXPIRED", await PhoneHttp.ErrorAsync(await DenyAsync(other, requestId)));
        Assert.Equal("PHONE_NOT_LINKED", await PhoneHttp.ErrorAsync(await DenyAsync(unlinked, requestId)));
        Assert.Equal("pending", await StatusAsync(browser, pending));
    }

    [Fact]
    public async Task ApprovingWithoutAUserVerifiedPasskey_IsRefused()
    {
        var user = await _factory.CreateUserAsync();
        using var phone = await _factory.LinkPhoneAsync(user);
        using var browser = _factory.CreateBrowser();
        var pending = await PasswordAsync(browser, user);
        var number = await StartAsync(browser, pending);

        var response = await ApproveAsync(phone, user, await RequestIdAsync(phone), number, """{"id":"AA","rawId":"AA","type":"public-key","response":{}}""");

        Assert.Equal("INVALID_PASSKEY_ASSERTION", await PhoneHttp.ErrorAsync(response));
        Assert.Equal("pending", await StatusAsync(browser, pending));
    }

    [Fact]
    public async Task AnApprovalCeremony_WorksOnceAndForItsRequestOnly()
    {
        var user = await _factory.CreateUserAsync();
        using var phone = await _factory.LinkPhoneAsync(user);
        using var browser = _factory.CreateBrowser();
        var pending = await PasswordAsync(browser, user);
        var number = await StartAsync(browser, pending);
        var requestId = await RequestIdAsync(phone);
        var used = await CeremonyAsync(phone, requestId);
        Assert.Equal("WRONG_NUMBER", await PhoneHttp.ErrorAsync(await ApproveWithAsync(phone, user, requestId, Other(number), used)));
        Assert.Equal("PASSKEY_CEREMONY_EXPIRED", await PhoneHttp.ErrorAsync(await ApproveWithAsync(phone, user, requestId, number, used)));

        var earlier = await CeremonyAsync(phone, requestId);
        number = await StartAsync(browser, pending);
        Assert.Equal("PASSKEY_CEREMONY_EXPIRED", await PhoneHttp.ErrorAsync(await ApproveWithAsync(phone, user, await RequestIdAsync(phone), number, earlier)));
    }

    [Fact]
    public async Task TwoWrongNumbers_CancelTheRequest()
    {
        var user = await _factory.CreateUserAsync();
        using var phone = await _factory.LinkPhoneAsync(user);
        using var browser = _factory.CreateBrowser();
        var pending = await PasswordAsync(browser, user);
        var number = await StartAsync(browser, pending);
        var requestId = await RequestIdAsync(phone);

        Assert.Equal("WRONG_NUMBER", await PhoneHttp.ErrorAsync(await ApproveAsync(phone, user, requestId, Other(number))));
        Assert.Equal("pending", await StatusAsync(browser, pending));
        Assert.Equal("WRONG_NUMBER", await PhoneHttp.ErrorAsync(await ApproveAsync(phone, user, requestId, Other(number))));

        Assert.Equal("mismatch", await StatusAsync(browser, pending));
        Assert.Equal("PHONE_REQUEST_EXPIRED", await PhoneHttp.ErrorAsync(await ApproveAsync(phone, user, requestId, number)));
        Assert.True(await AuditedAsync(user, "MFA_PHONE_APPROVAL_WRONG_NUMBER"));
        Assert.Equal(HttpStatusCode.OK, (await CodeAsync(browser, pending, user)).StatusCode);
    }

    [Fact]
    public async Task Denying_EndsTheSignIn_EmailsAndPauses()
    {
        var user = await _factory.CreateUserAsync();
        using var phone = await _factory.LinkPhoneAsync(user);
        using var browser = _factory.CreateBrowser();
        var pending = await PasswordAsync(browser, user);
        await StartAsync(browser, pending);

        Assert.Equal(HttpStatusCode.OK, (await DenyAsync(phone, await RequestIdAsync(phone))).StatusCode);

        Assert.Equal("denied", await StatusAsync(browser, pending));
        Assert.Equal("TOKEN_ALREADY_USED", await PhoneHttp.ErrorAsync(await CodeAsync(browser, pending, user)));
        Assert.Equal("PHONE_APPROVAL_PAUSED", await PhoneHttp.ErrorAsync(await PostAsync(browser, "/ui-api/session/mfa/approval", new { mfaPendingToken = await PasswordAsync(browser, user) })));
        Assert.Single(await _factory.MailToAsync(user), mail => mail.ApplicationName == "Sign-in rejected from your phone");
        Assert.True(await AuditedAsync(user, "MFA_PHONE_APPROVAL_DENIED"));
        Assert.True(await AuditedAsync(user, "MFA_PHONE_APPROVAL_THROTTLED"));
        // The pause only stops notifications: the user's own code still signs in.
        Assert.Equal(HttpStatusCode.OK, (await CodeAsync(browser, await PasswordAsync(browser, user), user)).StatusCode);
    }

    [Fact]
    public async Task ADeactivatedUsersPhone_WorksAgainOnlyOnceReactivated()
    {
        var user = await _factory.CreateUserAsync();
        using var phone = await _factory.LinkPhoneAsync(user);
        foreach (var active in new[] { false, true })
        {
            await _factory.QueryAsync(async db =>
            {
                (await db.Users.SingleAsync(item => item.Id == user.Id)).IsActive = active;
                return await db.SaveChangesAsync();
            });
            Assert.Equal(active, (await PhoneHttp.DataAsync(await phone.GetAsync("/ui-api/device"))).GetProperty("linked").GetBoolean());
        }
    }

    /// <summary>The user taps "No soy yo" and closes the page: the request is aborted right after it was decided.</summary>
    [Fact]
    public async Task ADenialWhosePageIsClosed_StillTakesEveryEffect()
    {
        var user = await _factory.CreateUserAsync();
        using var browser = _factory.CreateBrowser();
        var token = Guid.NewGuid().ToString("N");
        await using (var setup = _factory.Services.CreateAsyncScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<AuthCenterDbContext>();
            db.UserApprovalDevices.Add(new UserApprovalDevice { Id = Guid.NewGuid(), UserId = user.Id, Name = "Android", TokenHash = setup.ServiceProvider.GetRequiredService<ITokenService>().HashToken(token), CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var pending = await PasswordAsync(browser, user);
        await StartAsync(browser, pending);

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            using var closed = new CancellationTokenSource();
            var state = new CancelsOnceDecided(scope.ServiceProvider.GetRequiredService<ITransientStateStore>(), closed);
            var approvals = ActivatorUtilities.CreateInstance<PhoneApprovalService>(scope.ServiceProvider, state);
            var requestId = (await approvals.GetPhoneStateAsync(token)).Request!.Id;

            Assert.True((await approvals.DenyAsync(token, requestId, null, null, closed.Token)).IsSuccess);
            Assert.True(closed.IsCancellationRequested);
        }

        Assert.Equal("denied", await StatusAsync(browser, pending));
        Assert.Equal("TOKEN_ALREADY_USED", await PhoneHttp.ErrorAsync(await CodeAsync(browser, pending, user)));
        Assert.Equal("PHONE_APPROVAL_PAUSED", await PhoneHttp.ErrorAsync(await PostAsync(browser, "/ui-api/session/mfa/approval", new { mfaPendingToken = await PasswordAsync(browser, user) })));
        Assert.Single(await _factory.MailToAsync(user), mail => mail.ApplicationName == "Sign-in rejected from your phone");
        Assert.True(await AuditedAsync(user, "MFA_PHONE_APPROVAL_DENIED"));
    }

    private sealed class CancelsOnceDecided(ITransientStateStore inner, CancellationTokenSource closed) : ITransientStateStore
    {
        public async Task<bool> TryConsumeAsync(string purpose, string key, DateTime expiresAt, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var consumed = await inner.TryConsumeAsync(purpose, key, expiresAt, ct);
            if (purpose == "phone_request_decided")
                await closed.CancelAsync();
            return consumed;
        }

        public Task<bool> IsConsumedAsync(string purpose, string key, CancellationToken ct = default) => inner.IsConsumedAsync(purpose, key, ct);
        public Task SetAsync(string purpose, string key, string value, DateTime expiresAt, CancellationToken ct = default) => inner.SetAsync(purpose, key, value, expiresAt, ct);
        public Task<string?> GetAsync(string purpose, string key, CancellationToken ct = default) => inner.GetAsync(purpose, key, ct);
        public Task<string?> TakeAsync(string purpose, string key, CancellationToken ct = default) => inner.TakeAsync(purpose, key, ct);
        public Task RemoveAsync(string purpose, string key, CancellationToken ct = default) => inner.RemoveAsync(purpose, key, ct);
    }

    [Fact]
    public async Task ASixthRequestIn15Minutes_IsRefused()
    {
        var user = await _factory.CreateUserAsync();
        using var phone = await _factory.LinkPhoneAsync(user);
        using var browser = _factory.CreateBrowser();
        var pending = await PasswordAsync(browser, user);
        for (var count = 0; count < 4; count++)
            await StartAsync(browser, pending);
        var number = await StartAsync(browser, pending);
        Assert.Equal("PHONE_APPROVAL_PAUSED", await PhoneHttp.ErrorAsync(await PostAsync(browser, "/ui-api/session/mfa/approval", new { mfaPendingToken = pending })));

        // Refusing another one leaves the last request standing, and approving it starts the count again.
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(phone, user, await RequestIdAsync(phone), number)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await RedeemAsync(browser, pending)).StatusCode);
        using var next = _factory.CreateBrowser();
        await StartAsync(next, await PasswordAsync(next, user));
    }

    [Fact]
    public async Task ANewRequest_ReplacesThePrevious()
    {
        var user = await _factory.CreateUserAsync();
        using var phone = await _factory.LinkPhoneAsync(user);
        using var first = _factory.CreateBrowser();
        using var second = _factory.CreateBrowser();
        var firstPending = await PasswordAsync(first, user);
        var firstNumber = await StartAsync(first, firstPending);
        var firstRequest = await RequestIdAsync(phone);
        var secondPending = await PasswordAsync(second, user);
        await StartAsync(second, secondPending);

        Assert.NotEqual(firstRequest, await RequestIdAsync(phone));
        Assert.Equal("expired", await StatusAsync(first, firstPending));
        Assert.Equal("pending", await StatusAsync(second, secondPending));
        Assert.Equal("PHONE_REQUEST_EXPIRED", await PhoneHttp.ErrorAsync(await ApproveAsync(phone, user, firstRequest, firstNumber)));
    }

    [Fact]
    public async Task ARequest_ExpiresAfterTwoMinutes()
    {
        var user = await _factory.CreateUserAsync();
        using var phone = await _factory.LinkPhoneAsync(user);
        using var browser = _factory.CreateBrowser();
        var pending = await PasswordAsync(browser, user);
        var number = await StartAsync(browser, pending);
        var requestId = await RequestIdAsync(phone);

        _factory.Clock.Offset = TimeSpan.FromSeconds(121);
        try
        {
            Assert.Equal("expired", await StatusAsync(browser, pending));
            Assert.Equal(JsonValueKind.Null, (await PhoneHttp.DataAsync(await phone.GetAsync("/ui-api/device"))).GetProperty("request").ValueKind);
            Assert.Equal("PHONE_REQUEST_EXPIRED", await PhoneHttp.ErrorAsync(await ApproveAsync(phone, user, requestId, number)));
        }
        finally
        {
            _factory.Clock.Offset = TimeSpan.Zero;
        }
    }

    [Fact]
    public async Task ACodeTypedMeanwhile_EndsTheRequest()
    {
        var user = await _factory.CreateUserAsync();
        using var phone = await _factory.LinkPhoneAsync(user);
        using var browser = _factory.CreateBrowser();
        var pending = await PasswordAsync(browser, user);
        var number = await StartAsync(browser, pending);
        var requestId = await RequestIdAsync(phone);
        Assert.Equal(HttpStatusCode.OK, (await CodeAsync(browser, pending, user)).StatusCode);

        Assert.Equal(JsonValueKind.Null, (await PhoneHttp.DataAsync(await phone.GetAsync("/ui-api/device"))).GetProperty("request").ValueKind);
        Assert.Equal("PHONE_REQUEST_EXPIRED", await PhoneHttp.ErrorAsync(await ApproveAsync(phone, user, requestId, number)));
    }

    [Theory]
    [InlineData(PushDeliveryResult.Failed, true)]
    [InlineData(PushDeliveryResult.SubscriptionGone, false)]
    public async Task ANotificationThatDoesNotArrive_StillShowsTheRequestOnThePhone(PushDeliveryResult result, bool notificationsEnabled)
    {
        var user = await _factory.CreateUserAsync();
        using var phone = await _factory.LinkPhoneAsync(user);
        using var browser = _factory.CreateBrowser();
        var pending = await PasswordAsync(browser, user);
        int number;
        _factory.Push.Result = result;
        try
        {
            number = await StartAsync(browser, pending);
        }
        finally
        {
            _factory.Push.Result = PushDeliveryResult.Delivered;
        }

        var state = await PhoneHttp.DataAsync(await phone.GetAsync("/ui-api/device"));
        Assert.True(state.GetProperty("linked").GetBoolean());
        Assert.Equal(notificationsEnabled, state.GetProperty("notificationsEnabled").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await ApproveAsync(phone, user, state.GetProperty("request").GetProperty("id").GetGuid(), number)).StatusCode);
    }

    [Fact]
    public async Task WithoutPhones_TheAnswerSaysPhoneApprovalFalse()
    {
        var user = await _factory.CreateUserAsync();
        using var browser = _factory.CreateBrowser();
        var answer = await SignInAsync(browser, user);
        Assert.False(answer.GetProperty("phoneApproval").GetBoolean());
        Assert.Equal("PHONE_APPROVAL_UNAVAILABLE", await PhoneHttp.ErrorAsync(await PostAsync(browser, "/ui-api/session/mfa/approval", new { mfaPendingToken = answer.GetProperty("mfaPendingToken").GetString() })));

        using var phone = await _factory.LinkPhoneAsync(user);
        Assert.True((await SignInAsync(browser, user)).GetProperty("phoneApproval").GetBoolean());
    }

    [Fact]
    public async Task ThePhone_KeepsItsCookieFresh_AndAStrangerLearnsNothing()
    {
        var user = await _factory.CreateUserAsync();
        using var phone = await _factory.LinkPhoneAsync(user);
        using var stranger = _factory.CreateBrowser();

        var renewed = await phone.GetAsync("/ui-api/device");
        Assert.Contains(renewed.Headers.GetValues("Set-Cookie"), value => value.StartsWith(PhoneHttp.CookieName, StringComparison.Ordinal) && value.Contains("max-age=34560000", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("no-store", renewed.Headers.CacheControl!.ToString());

        var unknown = await PhoneHttp.DataAsync(await stranger.GetAsync("/ui-api/device"));
        Assert.False(unknown.GetProperty("linked").GetBoolean());
        Assert.Equal(JsonValueKind.Null, unknown.GetProperty("email").ValueKind);
        Assert.False(string.IsNullOrEmpty(unknown.GetProperty("vapidPublicKey").GetString()));
    }

    private async Task<bool> AuditedAsync(PhoneUser user, string action) =>
        await _factory.QueryAsync(db => db.AuditLogs.AnyAsync(log => log.UserId == user.Id && log.Action == action));

    private Task<string?> EndpointAsync(PhoneUser user) =>
        _factory.QueryAsync(db => db.UserApprovalDevices.Where(device => device.UserId == user.Id).Select(device => device.PushEndpoint).SingleAsync());

    private static int Other(int number) => number == 99 ? 10 : number + 1;

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object body) => client.PostAsJsonAsync(path, body);

    private static async Task<JsonElement> SignInAsync(HttpClient browser, PhoneUser user) => await PhoneHttp.DataAsync(await PostAsync(browser, "/ui-api/session/login",
        new LoginRequest { Email = user.Email, Password = user.Password, ApplicationCode = DomainConstants.SystemCodes.AuthCenter }));

    private static async Task<string> PasswordAsync(HttpClient browser, PhoneUser user) =>
        (await SignInAsync(browser, user)).GetProperty("mfaPendingToken").GetString()!;

    private static async Task<int> StartAsync(HttpClient browser, string pending)
    {
        var started = await PhoneHttp.DataAsync(await PostAsync(browser, "/ui-api/session/mfa/approval", new { mfaPendingToken = pending }));
        Assert.Equal(120, started.GetProperty("expiresIn").GetInt32());
        return started.GetProperty("number").GetInt32();
    }

    private static async Task<string> StatusAsync(HttpClient browser, string pending) =>
        (await PhoneHttp.DataAsync(await PostAsync(browser, "/ui-api/session/mfa/approval/status", new { mfaPendingToken = pending }))).GetProperty("status").GetString()!;

    private static async Task<Guid> RequestIdAsync(HttpClient phone) =>
        (await PhoneHttp.DataAsync(await phone.GetAsync("/ui-api/device"))).GetProperty("request").GetProperty("id").GetGuid();

    private static async Task<string> CeremonyAsync(HttpClient phone, Guid requestId) =>
        (await PhoneHttp.DataAsync(await PostAsync(phone, "/ui-api/device/approval/options", new { requestId }))).GetProperty("interactionId").GetString()!;

    /// <summary>What the phone does: start the fingerprint, then send it with the number.</summary>
    private static async Task<HttpResponseMessage> ApproveAsync(HttpClient phone, PhoneUser user, Guid requestId, int number, string? credential = null)
    {
        var options = await PostAsync(phone, "/ui-api/device/approval/options", new { requestId });
        return options.IsSuccessStatusCode
            ? await ApproveWithAsync(phone, user, requestId, number, (await PhoneHttp.DataAsync(options)).GetProperty("interactionId").GetString()!, credential)
            : options;
    }

    private static Task<HttpResponseMessage> ApproveWithAsync(HttpClient phone, PhoneUser user, Guid requestId, int number, string interactionId, string? credential = null) =>
        PostAsync(phone, "/ui-api/device/approval/approve", new ApproveSignInRequest
        {
            RequestId = requestId, Number = number, InteractionId = interactionId, CredentialJson = credential ?? PhoneHttp.Biometrics(user.Id)
        });

    private static Task<HttpResponseMessage> DenyAsync(HttpClient phone, Guid requestId) =>
        PostAsync(phone, "/ui-api/device/approval/deny", new { requestId });

    private static Task<HttpResponseMessage> RedeemAsync(HttpClient browser, string pending) =>
        PostAsync(browser, "/ui-api/session/mfa", new { mfaPendingToken = pending, phoneApproval = true });

    private static Task<HttpResponseMessage> CodeAsync(HttpClient browser, string pending, PhoneUser user) =>
        PostAsync(browser, "/ui-api/session/mfa", new { mfaPendingToken = pending, totpCode = TestTotp.Code(user.TotpSecret) });
}

/// <summary>Two phones answering at once: only SQL Server's unique index can prove that one of them wins.</summary>
public sealed class PhoneApprovalRelationalTests
{
    [RelationalFact]
    public async Task ParallelApproveAndDeny_HaveOneWinner()
    {
        await using var root = new SqlServerWebApplicationFactory(PhoneApprovalFactory.VapidSettings());
        await using var factory = root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => PhoneApprovalFactory.UseDoubles(services, new FakePushSender(), new OffsetClock())));

        for (var round = 0; round < 8; round++)
        {
            var (userId, token) = await CreateLinkedUserAsync(factory);
            var pending = await InScopeAsync(factory, services => Task.FromResult(services.GetRequiredService<ITokenService>().GenerateMfaPendingToken(userId, DomainConstants.SystemCodes.AuthCenter, "pwd")));
            var started = (await InScopeAsync(factory, services => services.GetRequiredService<IPhoneApprovalService>().StartAsync(pending, null, null))).Data!;
            var requestId = (await InScopeAsync(factory, services => services.GetRequiredService<IPhoneApprovalService>().GetPhoneStateAsync(token))).Request!.Id;
            var approval = await ApprovalAsync(factory, userId, token, requestId, started.Number);
            var duplicate = await ApprovalAsync(factory, userId, token, requestId, started.Number);

            var results = await Task.WhenAll(
                InScopeAsync(factory, services => services.GetRequiredService<IPhoneApprovalService>().ApproveAsync(token, approval, null, null)),
                InScopeAsync(factory, services => services.GetRequiredService<IPhoneApprovalService>().DenyAsync(token, requestId, null, null)),
                InScopeAsync(factory, services => services.GetRequiredService<IPhoneApprovalService>().ApproveAsync(token, duplicate, null, null)));

            Assert.Single(results, result => result.IsSuccess);
            var status = await InScopeAsync(factory, services => services.GetRequiredService<IPhoneApprovalService>().GetStatusAsync(pending));
            Assert.Equal(results[1].IsSuccess ? "denied" : "approved", status);
        }
    }

    private static async Task<ApproveSignInRequest> ApprovalAsync(WebApplicationFactory<Program> factory, Guid userId, string token, Guid requestId, int number) => new()
    {
        RequestId = requestId,
        Number = number,
        InteractionId = (await InScopeAsync(factory, services => services.GetRequiredService<IPhoneApprovalService>().GetApprovalOptionsAsync(token, requestId))).Data!.InteractionId!,
        CredentialJson = PhoneHttp.Biometrics(userId)
    };

    private static Task<(Guid UserId, string Token)> CreateLinkedUserAsync(WebApplicationFactory<Program> factory) => InScopeAsync(factory, async services =>
    {
        var db = services.GetRequiredService<AuthCenterDbContext>();
        var email = $"race-{Guid.NewGuid():N}@example.com";
        var user = new ApplicationUser { Id = Guid.NewGuid(), FullName = "Race", Email = email, UserName = email, EmailConfirmed = true, IsActive = true, CreatedAt = DateTime.UtcNow };
        Assert.True((await services.GetRequiredService<UserManager<ApplicationUser>>().CreateAsync(user)).Succeeded);
        var token = Guid.NewGuid().ToString("N");
        db.UserMfaCredentials.Add(new UserMfaCredential { Id = Guid.NewGuid(), UserId = user.Id, IsEnabled = true, EnabledAt = DateTime.UtcNow, CreatedAt = DateTime.UtcNow });
        db.UserApprovalDevices.Add(new UserApprovalDevice { Id = Guid.NewGuid(), UserId = user.Id, Name = "Android", TokenHash = services.GetRequiredService<ITokenService>().HashToken(token), CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return (user.Id, token);
    });

    private static async Task<T> InScopeAsync<T>(WebApplicationFactory<Program> factory, Func<IServiceProvider, Task<T>> act)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await act(scope.ServiceProvider);
    }
}
