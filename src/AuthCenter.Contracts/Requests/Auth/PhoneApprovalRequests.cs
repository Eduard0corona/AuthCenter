namespace AuthCenter.Contracts.Requests.Auth;

/// <summary>Asks for, or about, the phone approval of a sign-in that already passed its first factor.</summary>
public sealed class PhoneApprovalStepRequest
{
    public string MfaPendingToken { get; init; } = string.Empty;
}

/// <summary>Names the sign-in the phone is answering.</summary>
public sealed class PhoneSignInRequest
{
    public Guid RequestId { get; init; }
}

public sealed class ApproveSignInRequest
{
    public Guid RequestId { get; init; }

    /// <summary>The number the user reads on the screen where they are signing in.</summary>
    public int Number { get; init; }
    public string InteractionId { get; init; } = string.Empty;
    public string CredentialJson { get; init; } = string.Empty;
}
