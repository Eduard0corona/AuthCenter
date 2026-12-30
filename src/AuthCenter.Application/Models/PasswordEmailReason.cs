namespace AuthCenter.Application.Models;

/// <summary>Why somebody gets the email to choose a password, when they did not ask to replace theirs. The numbers travel in queued emails.</summary>
public enum PasswordEmailReason
{
    /// <summary>They asked for the link to enter an application, and nobody had confirmed that the address of their account is theirs.</summary>
    SignInLinkRequested = 1,

    /// <summary>They asked for a password for an account that never had one.</summary>
    FirstPassword = 2,

    /// <summary>They asked again for the email that confirms their address, and somebody else may have registered with it.</summary>
    ConfirmationRequested = 3
}
