namespace AuthCenter.Application.Models;

/// <param name="CredentialMark">Which credentials the account had when the step that issued the token proved one of them.</param>
public record MfaPendingTokenValidationResult(Guid UserId, string ApplicationCode, string TokenId, string? PrimaryMethod = null, string? CredentialMark = null);
