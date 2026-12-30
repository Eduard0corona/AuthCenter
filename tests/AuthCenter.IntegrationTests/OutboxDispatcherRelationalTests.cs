using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using AuthCenter.Application.Interfaces;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Security;
using AuthCenter.Infrastructure.Services;
using AuthCenter.Infrastructure.Settings;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// What the outbox does on SQL Server when a server does not answer: nobody else waits for it, each
/// attempt counts, and nothing is sent twice. Each test runs one cycle of the dispatcher.
/// </summary>
public sealed class OutboxDispatcherRelationalTests(OutboxDispatcherRelationalTests.OutboxDatabase database)
    : IClassFixture<OutboxDispatcherRelationalTests.OutboxDatabase>, IAsyncLifetime
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(20);

    private readonly EphemeralDataProtectionProvider _protection = new();
    private readonly string _mailbox = Path.Combine(Path.GetTempPath(), $"authcenter-outbox-{Guid.NewGuid():N}");
    private readonly Servers _servers = new();
    private readonly ServiceCollection _services = new();
    private ServiceProvider _provider = null!;
    private AuthCenterDbContext _db = null!;

    /// <summary>One migrated database for the class. It is only created if the tests run.</summary>
    public sealed class OutboxDatabase : IDisposable
    {
        private readonly Lazy<DbContextOptions<AuthCenterDbContext>> _options = new(() =>
        {
            var options = SqlServerHardeningTests.CreateOptions(SqlServerHardeningTests.BuildIsolatedConnectionString());
            using var db = new AuthCenterDbContext(options);
            db.Database.Migrate();
            return options;
        });

        public AuthCenterDbContext Open() => new(_options.Value);

        public void Dispose()
        {
            if (!_options.IsValueCreated)
                return;
            using var db = Open();
            db.Database.EnsureDeleted();
        }
    }

    public async Task InitializeAsync()
    {
        _services.AddScoped(_ => database.Open());
        _services.AddSingleton<IDataProtectionProvider>(_protection);
        _services.AddSingleton<IDateTimeProvider, DateTimeProvider>();
        _services.AddScoped<BackchannelLogoutQueue>();
        _services.AddSingleton(Options.Create(new JwtSettings { Issuer = "https://authcenter.test", RsaPrivateKeyPem = TestRsaKey.PrivateKeyPem }));
        _services.AddSingleton(Options.Create(new MfaSettings()));
        _services.AddSingleton<RsaSigningKeyRing>();
        _services.AddScoped<ITokenService, TokenService>();
        _services.AddScoped(_ => new SmtpEmailService(Options.Create(new EmailSettings { DevelopmentPickupDirectory = _mailbox }), Options.Create(new JwtSettings()), NullLogger<SmtpEmailService>.Instance));
        Deliver(BackchannelLogoutQueue.HttpClientName);
        Deliver(BackchannelLogoutQueue.OrganizationHttpClientName);
        _provider = _services.BuildServiceProvider();
        _db = database.Open();
        await _db.OutboxMessages.ExecuteDeleteAsync();

        void Deliver(string client) => _services.AddHttpClient(client, http => http.Timeout = _servers.Timeout)
            .ConfigurePrimaryHttpMessageHandler(() => new ToTheServers(_servers, client));
    }

    public async Task DisposeAsync()
    {
        _servers.Release();
        await _db.DisposeAsync();
        await _provider.DisposeAsync();
        if (Directory.Exists(_mailbox))
            Directory.Delete(_mailbox, recursive: true);
    }

    [RelationalFact]
    public async Task AnEmailBehindFifteenNoticesThatNobodyAnswers_GoesOutInTheFirstCycle()
    {
        var hanging = await NoticesAsync(Guid.NewGuid(), 15);
        _servers.Hang(hanging);
        await SendCodeAsync();

        var cycle = Dispatcher().DispatchBatchAsync(CancellationToken.None);

        await UntilAsync(() => _db.OutboxMessages.AnyAsync(message => message.Type == OutboxEmailService.MessageType && message.ProcessedAt != null));
        Assert.False(cycle.IsCompleted);
        Assert.Single(Directory.GetFiles(_mailbox));
        _servers.Release();
        await cycle;
    }

    [RelationalFact]
    public async Task ANoticeOfAuthCentersOwnApplications_DoesNotWaitForAnOrganization_NorTheReverse()
    {
        var hanging = await NoticesAsync(Guid.NewGuid(), 1);
        var own = await NoticesAsync(null, 1);
        _servers.Hang(hanging);
        var cycle = Dispatcher().DispatchBatchAsync(CancellationToken.None);
        await UntilAsync(() => DeliveredAsync(own));
        Assert.False(cycle.IsCompleted);
        _servers.Release();
        await cycle;

        _servers.Hang(own = await NoticesAsync(null, 1));
        var organizations = await NoticesAsync(Guid.NewGuid(), 1);
        cycle = Dispatcher().DispatchBatchAsync(CancellationToken.None);
        await UntilAsync(() => DeliveredAsync(organizations));
        Assert.False(cycle.IsCompleted);
        _servers.Release();
        await cycle;
        Assert.True(await DeliveredAsync(own));
    }

    [RelationalFact]
    public async Task WhileAnOrganizationsServerHangs_TheNoticesOfAnotherGoOut()
    {
        _servers.Hang(await NoticesAsync(Guid.NewGuid(), 15));
        var healthy = await NoticesAsync(Guid.NewGuid(), 3);

        var cycle = Dispatcher().DispatchBatchAsync(CancellationToken.None);

        await UntilAsync(() => DeliveredAsync(healthy));
        Assert.False(cycle.IsCompleted);
        _servers.Release();
        await cycle;
    }

    [RelationalFact]
    public async Task HoweverManyOrganizationsAreSlow_EachHasItsTurnInEveryCycle_FourAtOnce()
    {
        _servers.Timeout = TimeSpan.FromMilliseconds(300);
        var slow = new List<string>();
        for (var number = 0; number < 6; number++)
            slow.Add(await NoticesAsync(Guid.NewGuid(), 15));
        slow.ForEach(_servers.Hang);
        var healthy = await NoticesAsync(Guid.NewGuid(), 3);

        await Dispatcher(turn: TimeSpan.FromMilliseconds(400)).DispatchBatchAsync(CancellationToken.None);

        Assert.True(await DeliveredAsync(healthy));
        Assert.Equal(4, _servers.MostAtOnce);
        // A turn ends with the first notice that goes over it, not with the whole queue.
        Assert.All(slow, client => Assert.InRange(_servers.Received.Count(notice => notice.Client == client), 1, 2));
        Assert.Equal(_servers.Received.Count(notice => slow.Contains(notice.Client)), await _db.OutboxMessages.SumAsync(message => message.AttemptCount));
    }

    [RelationalFact]
    public async Task AServerThatDoesNotAnswer_IsAFailedAttempt_UntilTheLastOne()
    {
        _servers.Timeout = TimeSpan.FromMilliseconds(100);
        var (external, own) = (await NoticesAsync(Guid.NewGuid(), 2), await NoticesAsync(null, 2));
        _servers.Hang(external);
        _servers.Hang(own);
        foreach (var type in await _db.OutboxMessages.Select(message => message.Type).Distinct().ToListAsync())
        {
            var last = await _db.OutboxMessages.Where(message => message.Type == type).Select(message => message.Id).FirstAsync();
            await _db.OutboxMessages.Where(message => message.Id == last).ExecuteUpdateAsync(set => set.SetProperty(message => message.AttemptCount, BackchannelLogoutQueue.MaximumAttempts - 1));
        }

        var before = DateTime.UtcNow;
        await Dispatcher().DispatchBatchAsync(CancellationToken.None);

        var messages = await _db.OutboxMessages.AsNoTracking().OrderBy(message => message.AttemptCount).ToListAsync();
        Assert.Equal([1, 1, 10, 10], messages.Select(message => message.AttemptCount));
        Assert.All(messages, message => Assert.Contains("Timeout", message.LastError, StringComparison.Ordinal));
        Assert.All(messages, message => Assert.Null(message.LockedUntil));
        Assert.All(messages[..2], message => Assert.Null(message.ProcessedAt));
        Assert.All(messages[..2], message => Assert.True(message.NextAttemptAt >= before.AddMinutes(2)));
        Assert.All(messages[2..], message => Assert.NotNull(message.ProcessedAt));
    }

    [RelationalFact]
    public async Task StoppingTheService_CountsNoAttempt()
    {
        var hanging = await NoticesAsync(Guid.NewGuid(), 1);
        _servers.Hang(hanging);
        using var stopping = new CancellationTokenSource();
        var cycle = Dispatcher().DispatchBatchAsync(stopping.Token);
        await UntilAsync(() => Task.FromResult(!_servers.Received.IsEmpty));

        await stopping.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cycle);
        var message = await _db.OutboxMessages.AsNoTracking().SingleAsync();
        Assert.Equal(0, message.AttemptCount);
        Assert.Null(message.ProcessedAt);
        Assert.Null(message.LastError);
    }

    [RelationalFact]
    public async Task TwoInstances_SendEachMessageOnce()
    {
        _servers.Delay = TimeSpan.FromMilliseconds(20);
        await NoticesAsync(Guid.NewGuid(), 12);
        await NoticesAsync(null, 12);
        for (var number = 0; number < 8; number++)
            await SendCodeAsync();

        await Task.WhenAll(Dispatcher().DispatchBatchAsync(CancellationToken.None), Dispatcher().DispatchBatchAsync(CancellationToken.None));

        Assert.False(await _db.OutboxMessages.AnyAsync(message => message.ProcessedAt == null));
        Assert.Equal(24, _servers.Received.Count);
        Assert.Equal(24, _servers.Received.Distinct().Count());
        Assert.Equal(8, Directory.GetFiles(_mailbox).Length);
    }

    /// <summary>While the first is delivered, another instance tries the second one, which fails.</summary>
    [RelationalFact]
    public async Task AMessageThatAnotherInstanceTriedMeanwhile_WaitsForItsNextAttempt()
    {
        await NoticesAsync(null, 2);
        _servers.OnReceived = () => Meanwhile(db => db.OutboxMessages.Where(message => message.LockedUntil == null)
            .ExecuteUpdateAsync(set => set.SetProperty(message => message.NextAttemptAt, DateTime.UtcNow.AddMinutes(2))));

        await Dispatcher().DispatchBatchAsync(CancellationToken.None);

        Assert.Single(_servers.Received);
    }

    [RelationalFact]
    public async Task EachMessageIsLocked_FromTheMomentItIsTaken()
    {
        await NoticesAsync(null, 2);
        var (locks, pause) = (new List<DateTime>(), TimeSpan.FromMilliseconds(500));
        _servers.OnReceived = async () =>
        {
            await Meanwhile(async db => locks.Add((await db.OutboxMessages.Where(message => message.LockedUntil != null).Select(message => message.LockedUntil).SingleAsync())!.Value));
            await Task.Delay(pause);
        };

        await Dispatcher().DispatchBatchAsync(CancellationToken.None);

        Assert.Equal(2, locks.Count);
        Assert.True(locks[1] - locks[0] >= pause, $"Locked until {locks[0]:O} and {locks[1]:O}");
    }

    [RelationalFact]
    public async Task ANoticeOfAnOrganization_IsGivenUpTwelveHoursAfterItWasCreated()
    {
        var (late, recent, own) = (await NoticesAsync(Guid.NewGuid(), 1), await NoticesAsync(Guid.NewGuid(), 1), await NoticesAsync(null, 1));
        await AgeAsync(late, TimeSpan.FromHours(12.1));
        await AgeAsync(recent, TimeSpan.FromHours(11.9));
        await AgeAsync(own, TimeSpan.FromHours(12.1));

        await Dispatcher().DispatchBatchAsync(CancellationToken.None);

        Assert.Equal(new[] { recent, own }.Order(), _servers.Received.Select(notice => notice.Client).Order());
        Assert.False(await _db.OutboxMessages.AnyAsync(message => message.ProcessedAt == null));
        Assert.Contains("12 hours", (await _db.OutboxMessages.SingleAsync(message => message.LastError != null)).LastError, StringComparison.Ordinal);
    }

    /// <summary>As an earlier version queued it, with the type that the internal applications use.</summary>
    [RelationalFact]
    public async Task ANoticeOfAnOrganizationWithTheEarlierType_IsStillDelivered_AndOnlyToPublicAddresses()
    {
        var external = await NoticesAsync(Guid.NewGuid(), 1);
        Assert.Equal(1, await _db.OutboxMessages.ExecuteUpdateAsync(set => set.SetProperty(message => message.Type, "backchannel-logout.v1")));

        await Dispatcher().DispatchBatchAsync(CancellationToken.None);

        Assert.True(await DeliveredAsync(external));
        Assert.Equal(BackchannelLogoutQueue.OrganizationHttpClientName, Assert.Single(_servers.HttpClients));
    }

    // --- Steps -----------------------------------------------------------------------------------

    private OutboxDispatcherService Dispatcher(TimeSpan? turn = null) => new(
        _provider.GetRequiredService<IServiceScopeFactory>(), _protection, _provider.GetRequiredService<IHttpClientFactory>(), NullLogger<OutboxDispatcherService>.Instance)
    {
        OrganizationTurn = turn ?? TimeSpan.FromSeconds(10)
    };

    /// <summary>An application, internal without an organization, and that many people whose sessions in it end.</summary>
    private async Task<string> NoticesAsync(Guid? organization, int people)
    {
        var now = DateTime.UtcNow;
        var id = $"client-{Guid.NewGuid():N}";
        if (organization is { } owner)
            _db.Organizations.Add(new Organization { Id = owner, Name = id, Status = OrganizationStatus.Active, CreatedAt = now });
        var application = new ApplicationSystem { Id = Guid.NewGuid(), Code = $"X{Guid.NewGuid():N}"[..12], Name = "Notices", OrganizationId = organization, CreatedAt = now };
        var client = new OAuthClient
        {
            Id = Guid.NewGuid(), ApplicationSystemId = application.Id, ClientId = id, DisplayName = "Notices", ClientType = OAuthClientType.Public, LoginUrl = "/login",
            BackchannelLogoutUri = $"https://app.example.test/{id}", CreatedAt = now
        };
        _db.AddRange(application, client);
        var sessions = Enumerable.Range(0, people)
            .Select(_ => new SingleSignOnSessionClient { SessionId = Guid.NewGuid(), OAuthClientId = client.Id, UserId = Guid.NewGuid(), CreatedAt = now, LastIssuedAt = now }).ToList();
        _db.AddRange(sessions);
        await _db.SaveChangesAsync();
        var queue = new BackchannelLogoutQueue(_db, _protection, new DateTimeProvider());
        foreach (var session in sessions)
            Assert.Equal(1, await queue.EnqueueAsync(session.UserId, [session.SessionId], null, CancellationToken.None));
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return id;
    }

    private Task SendCodeAsync() =>
        ((IEmailService)new OutboxEmailService(_db, _protection)).SendMfaEmailOtpAsync("ana@example.com", "Ana", "the code");

    /// <summary>Whether every notice of the client was delivered.</summary>
    private async Task<bool> DeliveredAsync(string client)
    {
        var queue = new BackchannelLogoutQueue(_db, _protection, new DateTimeProvider());
        var notices = (await _db.OutboxMessages.AsNoTracking().Where(message => message.Type != OutboxEmailService.MessageType).ToListAsync())
            .Where(message => queue.Read(message).ClientId == client).ToList();
        return notices.Count > 0 && notices.TrueForAll(message => message is { ProcessedAt: not null, LastError: null });
    }

    private async Task AgeAsync(string client, TimeSpan age)
    {
        var queue = new BackchannelLogoutQueue(_db, _protection, new DateTimeProvider());
        var ids = (await _db.OutboxMessages.AsNoTracking().ToListAsync()).Where(message => queue.Read(message).ClientId == client).Select(message => message.Id).ToList();
        await _db.OutboxMessages.Where(message => ids.Contains(message.Id)).ExecuteUpdateAsync(set => set.SetProperty(message => message.CreatedAt, DateTime.UtcNow - age));
    }

    /// <summary>From another connection, as another instance would.</summary>
    private async Task Meanwhile(Func<AuthCenterDbContext, Task> change)
    {
        await using var db = database.Open();
        await change(db);
    }

    private static async Task UntilAsync(Func<Task<bool>> happened)
    {
        using var waiting = new CancellationTokenSource(Soon);
        while (!await happened())
        {
            Assert.False(waiting.IsCancellationRequested, "It did not happen in time.");
            await Task.Delay(25);
        }
    }

    /// <summary>The applications at the other end: those told to hang answer nothing until they are released.</summary>
    private sealed class Servers
    {
        private readonly ConcurrentDictionary<string, bool> _hanging = new();
        private readonly Lock _counting = new();
        private TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _now;

        public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(2);
        public TimeSpan Delay { get; set; }
        public Func<Task> OnReceived { get; set; } = () => Task.CompletedTask;
        public ConcurrentQueue<(string Client, string Person)> Received { get; } = new();
        public ConcurrentQueue<string> HttpClients { get; } = new();
        public int MostAtOnce { get; private set; }

        public void Hang(string client) => _hanging[client] = true;

        public void Release()
        {
            _hanging.Clear();
            Interlocked.Exchange(ref _released, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        }

        public async Task ReceiveAsync(string client, string person, CancellationToken ct)
        {
            var released = _released.Task;
            Received.Enqueue((client, person));
            lock (_counting)
                MostAtOnce = Math.Max(MostAtOnce, ++_now);
            try
            {
                await OnReceived();
                await Task.Delay(Delay, ct);
                if (_hanging.ContainsKey(client))
                    await released.WaitAsync(ct);
            }
            finally
            {
                lock (_counting)
                    _now--;
            }
        }
    }

    private sealed class ToTheServers(Servers servers, string httpClient) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct));
            servers.HttpClients.Enqueue(httpClient);
            await servers.ReceiveAsync(request.RequestUri!.AbsolutePath[1..], new JwtSecurityTokenHandler().ReadJwtToken(form["logout_token"]).Subject, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
