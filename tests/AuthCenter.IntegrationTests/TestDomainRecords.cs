using System.Collections.Concurrent;
using AuthCenter.Application.Interfaces;

namespace AuthCenter.IntegrationTests;

/// <summary>A DNS where tests publish records. What is not published is missing.</summary>
public sealed class TestDomainRecords : IDomainRecords
{
    private readonly ConcurrentDictionary<(string Name, string Value), byte> _published = new();
    private readonly ConcurrentDictionary<string, Func<CancellationToken, Task<DomainRecordResult>>> _answers = new();

    private readonly ConcurrentQueue<string> _asked = new();

    /// <summary>The names that were looked for, in order.</summary>
    public IReadOnlyList<string> Asked => [.. _asked];

    /// <summary>What it says of the records that nobody published.</summary>
    public DomainRecordResult Otherwise { get; init; } = DomainRecordResult.Missing;

    public void Publish(string name, string value) => _published[(name, value)] = 0;

    /// <summary>Answers this about the name, whatever is published, until it is told to stop with null.</summary>
    public void Answer(string name, Func<CancellationToken, Task<DomainRecordResult>>? answer)
    {
        if (answer is null)
            _answers.TryRemove(name, out _);
        else
            _answers[name] = answer;
    }

    public void Answer(string name, DomainRecordResult result) => Answer(name, _ => Task.FromResult(result));

    public Task<DomainRecordResult> FindTxtAsync(string name, string value, CancellationToken ct = default)
    {
        _asked.Enqueue(name);
        return _answers.TryGetValue(name, out var answer) ? answer(ct) : Task.FromResult(_published.ContainsKey((name, value)) ? DomainRecordResult.Found : Otherwise);
    }
}
