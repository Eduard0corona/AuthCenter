using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AuthCenter.Application.Interfaces;
using AuthCenter.Infrastructure.Services.Organizations;
using AuthCenter.Infrastructure.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AuthCenter.IntegrationTests;

/// <summary>What the real client makes of what a DNS server answers.</summary>
public sealed class DnsDomainRecordsTests
{
    private const string Name = "_authcenter.acme.example";
    private const string Value = "authcenter-domain-verification=what-was-asked-for";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ItIsFound_WhateverSurroundsIt()
    {
        using var dns = new FakeDns();

        // A DNS server splits what is longer than 255 characters, and may split anything.
        Assert.Equal(DomainRecordResult.Found, await AskAsync(dns, query => FakeDns.Reply(query, FakeDns.Txt(Value[..20], Value[20..]))));
        Assert.Equal(DomainRecordResult.Found, await AskAsync(dns, query => FakeDns.Reply(query, FakeDns.Txt("v=spf1 -all"), FakeDns.Txt(Value), FakeDns.Txt("ñ"), FakeDns.Txt(""))));
        Assert.Equal(DomainRecordResult.Found, await AskAsync(dns, query => FakeDns.Reply(query, FakeDns.Cname("records.acme.example"), FakeDns.TxtOf("records.acme.example", Value))));
        Assert.All(dns.Asked, asked => Assert.Equal((Name, 16), asked));
    }

    [Fact]
    public async Task AnAnswerWithoutIt_IsMissing()
    {
        using var dns = new FakeDns();

        Assert.Equal(DomainRecordResult.Missing, await AskAsync(dns, query => FakeDns.Reply(query, FakeDns.Txt("another value"))));
        Assert.Equal(DomainRecordResult.Missing, await AskAsync(dns, query => FakeDns.Reply(query, FakeDns.Txt(Value.ToUpperInvariant()), FakeDns.Txt(Value + "x"), FakeDns.Txt($"\"{Value}\""))));
        // Two records are not one that was split.
        Assert.Equal(DomainRecordResult.Missing, await AskAsync(dns, query => FakeDns.Reply(query, FakeDns.Txt(Value[..20]), FakeDns.Txt(Value[20..]))));
        Assert.Equal(DomainRecordResult.Missing, await AskAsync(dns, query => FakeDns.Reply(query, FakeDns.Cname("records.acme.example"))));
        Assert.Equal(DomainRecordResult.Missing, await AskAsync(dns, query => FakeDns.Reply(query)));
        Assert.Equal(DomainRecordResult.Missing, await AskAsync(dns, query => FakeDns.Reply(query, FakeDns.NxDomain)));
    }

    [Fact]
    public async Task NothingIsRemembered()
    {
        using var dns = new FakeDns { Answer = query => FakeDns.Reply(query, FakeDns.NxDomain) };
        var records = Records(dns.Address);

        Assert.Equal(DomainRecordResult.Missing, await records.FindTxtAsync(Name, Value));
        dns.Answer = query => FakeDns.Reply(query, FakeDns.Txt(Value));
        Assert.Equal(DomainRecordResult.Found, await records.FindTxtAsync(Name, Value));
        dns.Answer = query => FakeDns.Reply(query);
        Assert.Equal(DomainRecordResult.Missing, await records.FindTxtAsync(Name, Value));
    }

    [Fact]
    public async Task WithoutAnAnswer_NothingIsKnown()
    {
        const int refused = 5;
        using var failing = new FakeDns { Answer = query => FakeDns.Reply(query, FakeDns.ServerFailure) };
        using var refusing = new FakeDns { Answer = query => FakeDns.Reply(query, refused) };
        using var silent = new FakeDns { Answer = _ => null };
        // It asks to be called over TCP, and says nothing there.
        using var hanging = new FakeDns { Answer = FakeDns.Truncated, AnswerOverTcp = _ => null };
        using var alsoSilent = new FakeDns { Answer = _ => null };
        using var closed = new FakeDns();
        var nobody = closed.Address;
        closed.Dispose();

        var results = await Task.WhenAll(new string[][] { [failing.Address], [refusing.Address], [silent.Address], [hanging.Address], [nobody], [silent.Address, alsoSilent.Address] }.Select(async servers =>
        {
            var watch = Stopwatch.StartNew();
            return (Result: await Records(servers).FindTxtAsync(Name, Value), watch.Elapsed);
        }));

        Assert.All(results, item => Assert.Equal(DomainRecordResult.NoAnswer, item.Result));
        Assert.All(results, item => Assert.True(item.Elapsed < Limit, $"{item.Elapsed}"));
    }

    [Fact]
    public async Task WhatCannotBeRead_IsNoAnswer()
    {
        using var dns = new FakeDns { AnswerOverTcp = _ => [1] };

        // Names that point to themselves, more records than there are, and noise.
        foreach (var broken in new Func<byte[], byte[]>[]
        {
            query => FakeDns.Reply(query, [0xC0, (byte)FakeDns.QuestionEnd(query), 0, 16, 0, 1, 0, 0, 0, 0, 0, 0]),
            query => { var reply = FakeDns.Reply(query, FakeDns.Txt(Value)); BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(6), ushort.MaxValue); return reply; },
            query => FakeDns.Reply(query, FakeDns.Txt(Value))[..^4],
            query => [.. query[..2], .. Enumerable.Repeat((byte)0xFF, 600)],
            _ => [1, 2, 3],
            _ => []
        })
        {
            dns.AnswerOverTcp = broken;
            var watch = Stopwatch.StartNew();
            Assert.Equal(DomainRecordResult.NoAnswer, await AskAsync(dns, broken));
            Assert.True(watch.Elapsed < Limit, $"{watch.Elapsed}");
        }

        Assert.Equal(DomainRecordResult.Found, await AskAsync(dns, query => FakeDns.Reply(query, FakeDns.Txt(Value))));
    }

    [Fact]
    public async Task AHugeAnswer_IsReadOverTcp()
    {
        var others = Enumerable.Range(0, 230).Select(number => FakeDns.Txt($"{number}{new string('x', 240)}")).ToArray();
        using var dns = new FakeDns { AnswerOverTcp = query => FakeDns.Reply(query, [.. others, FakeDns.Txt(Value)]) };

        Assert.Equal(DomainRecordResult.Found, await AskAsync(dns, FakeDns.Truncated));
    }

    /// <summary>The longest, and one that was written in Unicode.</summary>
    [Fact]
    public async Task EveryNameThatCanBeAdded_CanBeAskedFor()
    {
        using var dns = new FakeDns { Answer = query => FakeDns.Reply(query, FakeDns.Txt(Value)) };
        string[] names = [string.Join('.', Enumerable.Repeat("ñandú", 14)) + ".aaaaa.рф", $"{new string('a', 63)}.{new string('b', 63)}.{new string('c', 63)}.{new string('d', 44)}.com"];

        foreach (var name in names.Select(name => $"_authcenter.{Domain.Common.DomainNames.Normalize(name)}"))
        {
            Assert.Equal(DomainRecordResult.Found, await Records(dns.Address).FindTxtAsync(name, Value));
            Assert.Equal((name, 16), dns.Asked.Last());
        }
    }

    /// <summary>The first that says yes or no decides: a server that is down must not turn a "no" into silence.</summary>
    [Fact]
    public async Task TheFirstThatSaysNo_Decides()
    {
        foreach (var no in new Func<byte[], byte[]>[] { query => FakeDns.Reply(query, FakeDns.NxDomain), query => FakeDns.Reply(query), query => FakeDns.Reply(query, FakeDns.Txt("another value")) })
        {
            using var first = new FakeDns { Answer = no };
            using var silent = new FakeDns { Answer = _ => null };
            var watch = Stopwatch.StartNew();

            Assert.Equal(DomainRecordResult.Missing, await Records(first.Address, silent.Address).FindTxtAsync(Name, Value));

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"{watch.Elapsed}");
            Assert.Empty(silent.Asked);
        }
    }

    [Fact]
    public async Task WithoutAnAnswer_TheNextIsAsked()
    {
        const int refused = 5;
        using var silent = new FakeDns { Answer = _ => null };
        using var alsoSilent = new FakeDns { Answer = _ => null };
        using var failing = new FakeDns { Answer = query => FakeDns.Reply(query, FakeDns.ServerFailure) };
        using var refusing = new FakeDns { Answer = query => FakeDns.Reply(query, refused) };
        using var yes = new FakeDns { Answer = query => FakeDns.Reply(query, FakeDns.Txt(Value)) };
        using var no = new FakeDns { Answer = query => FakeDns.Reply(query, FakeDns.NxDomain) };

        var results = await Task.WhenAll(new string[][]
        {
            [silent.Address, yes.Address], [failing.Address, yes.Address], [refusing.Address, yes.Address],
            // Two of three down.
            [silent.Address, alsoSilent.Address, yes.Address],
            [silent.Address, no.Address]
        }.Select(servers => Records(servers).FindTxtAsync(Name, Value)));

        Assert.Equal([DomainRecordResult.Found, DomainRecordResult.Found, DomainRecordResult.Found, DomainRecordResult.Found, DomainRecordResult.Missing], results);
    }

    /// <summary>An answer that got lost, or a server that failed for a moment.</summary>
    [Fact]
    public async Task EachServer_IsAskedTwice()
    {
        using var silentOnce = new FakeDns();
        using var failingOnce = new FakeDns();
        silentOnce.Answer = query => silentOnce.Asked.Count == 1 ? null : FakeDns.Reply(query, FakeDns.Txt(Value));
        failingOnce.Answer = query => failingOnce.Asked.Count == 1 ? FakeDns.Reply(query, FakeDns.ServerFailure) : FakeDns.Reply(query, FakeDns.Txt(Value));

        Assert.Equal(DomainRecordResult.Found, await Records(silentOnce.Address).FindTxtAsync(Name, Value));
        Assert.Equal(DomainRecordResult.Found, await Records(failingOnce.Address).FindTxtAsync(Name, Value));
        Assert.Equal((2, 2), (silentOnce.Asked.Count, failingOnce.Asked.Count));
    }

    /// <summary>
    /// The operator looks for these words in the log. It may have been read while the system had no
    /// network: it goes on by itself once there is one.
    /// </summary>
    [Fact]
    public async Task WithoutAServerToAsk_ItIsLogged_AndTriedAgain()
    {
        using var dns = new FakeDns { Answer = query => FakeDns.Reply(query, FakeDns.Txt(Value)) };
        var settings = new OrganizationSettings { DnsServers = ["nowhere"] };
        var log = new WarningLog();
        var records = new DnsDomainRecords(Options.Create(settings), log);

        Assert.Equal(DomainRecordResult.NoAnswer, await records.FindTxtAsync(Name, Value));
        Assert.Equal(DomainRecordResult.NoAnswer, await records.FindTxtAsync(Name, Value));
        Assert.Equal(Enumerable.Repeat($"There is no DNS server to ask for {Name}.", 2), log.Warnings);

        settings.DnsServers = [dns.Address];
        Assert.Equal(DomainRecordResult.Found, await records.FindTxtAsync(Name, Value));
        Assert.Equal(2, log.Warnings.Count);
    }

    private sealed class WarningLog : ILogger<DnsDomainRecords>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Warnings.Add(formatter(state, exception));
        }
    }

    /// <summary>Whoever asked has left: that says nothing about the record.</summary>
    [Fact]
    public async Task ACancelledQuery_IsNotAnAnswer()
    {
        using var silent = new FakeDns { Answer = _ => null };
        using var cancellation = new CancellationTokenSource();
        var watch = Stopwatch.StartNew();

        var asking = Records(silent.Address).FindTxtAsync(Name, Value, cancellation.Token);
        await silent.WasAsked.WaitAsync(Limit);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => asking);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"{watch.Elapsed}");
    }

    private static Task<DomainRecordResult> AskAsync(FakeDns dns, Func<byte[], byte[]?> answer)
    {
        dns.Answer = answer;
        return Records(dns.Address).FindTxtAsync(Name, Value);
    }

    private static DnsDomainRecords Records(params string[] servers) =>
        new(Options.Create(new OrganizationSettings { DnsServers = servers }), NullLogger<DnsDomainRecords>.Instance);

    /// <summary>A DNS server of this computer that answers what the test says, or nothing.</summary>
    private sealed class FakeDns : IDisposable
    {
        public const int ServerFailure = 2;
        public const int NxDomain = 3;

        private readonly UdpClient _udp;
        private readonly TcpListener _tcp;
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FakeDns()
        {
            // The same port for both, which another program may have taken in one of them.
            while (true)
            {
                _tcp = new TcpListener(IPAddress.Loopback, 0);
                _tcp.Start();
                try
                {
                    _udp = new UdpClient((IPEndPoint)_tcp.LocalEndpoint);
                    break;
                }
                catch (SocketException)
                {
                    _tcp.Stop();
                }
            }
            Address = _tcp.LocalEndpoint.ToString()!;
            _ = ServeUdpAsync();
            _ = ServeTcpAsync();
        }

        public string Address { get; }
        public ConcurrentQueue<(string Name, int Type)> Asked { get; } = new();
        public Task WasAsked => _asked.Task;
        public Func<byte[], byte[]?> Answer { get; set; } = query => Reply(query);
        public Func<byte[], byte[]?> AnswerOverTcp { get; set; } = query => Reply(query);

        public static byte[] Txt(params string[] strings) => Record([0xC0, 12], 16, Strings(strings));
        public static byte[] TxtOf(string owner, string value) => Record(Encode(owner), 16, Strings([value]));
        public static byte[] Cname(string target) => Record([0xC0, 12], 5, Encode(target));

        public static byte[] Truncated(byte[] query)
        {
            var reply = Reply(query);
            reply[2] |= 0x02;
            return reply;
        }

        public static byte[] Reply(byte[] query, params byte[][] records) => Reply(query, 0, records);

        public static byte[] Reply(byte[] query, int code, params byte[][] records)
        {
            var question = QuestionEnd(query);
            byte[] reply = [query[0], query[1], 0x81, (byte)(0x80 | code), 0, 1, 0, 0, 0, 0, 0, 0, .. query[12..question], .. records.SelectMany(record => record)];
            BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(6), (ushort)records.Length);
            return reply;
        }

        public void Dispose()
        {
            _stop.Cancel();
            _udp.Dispose();
            _tcp.Stop();
        }

        private async Task ServeUdpAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                var query = await _udp.ReceiveAsync(_stop.Token);
                Asked.Enqueue(Question(query.Buffer));
                _asked.TrySetResult();
                if (Answer(query.Buffer) is { } reply)
                    await _udp.SendAsync(reply, query.RemoteEndPoint, _stop.Token);
            }
        }

        private async Task ServeTcpAsync()
        {
            while (!_stop.IsCancellationRequested)
                _ = ServeAsync(await _tcp.AcceptTcpClientAsync(_stop.Token));

            async Task ServeAsync(TcpClient client)
            {
                using var _ = client;
                var stream = client.GetStream();
                var length = new byte[2];
                while (await stream.ReadAtLeastAsync(length, 2, throwOnEndOfStream: false, _stop.Token) == 2)
                {
                    var query = new byte[BinaryPrimitives.ReadUInt16BigEndian(length)];
                    await stream.ReadExactlyAsync(query, _stop.Token);
                    if (AnswerOverTcp(query) is not { } reply)
                        continue;
                    BinaryPrimitives.WriteUInt16BigEndian(length, checked((ushort)reply.Length));
                    await stream.WriteAsync((byte[])[.. length, .. reply], _stop.Token);
                }
            }
        }

        private static byte[] Record(byte[] owner, byte type, byte[] data) => [.. owner, 0, type, 0, 1, 0, 0, 0, 60, (byte)(data.Length >> 8), (byte)data.Length, .. data];
        private static byte[] Strings(string[] strings) => [.. strings.Select(Encoding.UTF8.GetBytes).SelectMany(bytes => (byte[])[checked((byte)bytes.Length), .. bytes])];
        private static byte[] Encode(string name) => [.. Strings(name.Split('.')), 0];

        private static (string Name, int Type) Question(byte[] query)
        {
            var labels = new List<string>();
            var index = 12;
            for (; query[index] != 0; index += query[index] + 1)
                labels.Add(Encoding.ASCII.GetString(query, index + 1, query[index]));
            return (string.Join('.', labels), BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(index + 1)));
        }

        public static int QuestionEnd(byte[] query)
        {
            var index = 12;
            while (query[index] != 0)
                index += query[index] + 1;
            return index + 5;
        }
    }
}
