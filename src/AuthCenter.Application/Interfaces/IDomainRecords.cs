namespace AuthCenter.Application.Interfaces;

public enum DomainRecordResult
{
    Found,

    /// <summary>The DNS answered, and the record is not there.</summary>
    Missing,

    /// <summary>The DNS did not answer, or could not: nothing is known about the record.</summary>
    NoAnswer
}

/// <summary>What is published in the DNS.</summary>
public interface IDomainRecords
{
    /// <summary>
    /// Looks for a TXT record with exactly this value. It takes seconds when the DNS does not answer, so
    /// never call it with a transaction or a lock open.
    /// </summary>
    Task<DomainRecordResult> FindTxtAsync(string name, string value, CancellationToken ct = default);
}
