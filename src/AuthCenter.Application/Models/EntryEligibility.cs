namespace AuthCenter.Application.Models;

/// <summary>What accepting would do for somebody without access to an organization's application.</summary>
public enum EntryEligibility
{
    /// <summary>They would enter.</summary>
    Open,
    /// <summary>Nothing: it is not open, or not to them, who may have been withdrawn from it.</summary>
    NotOpen,
    /// <summary>They would enter once they confirm their address.</summary>
    EmailNotConfirmed,
    /// <summary>They would enter if there were room: it is in testing and has as many people as it may.</summary>
    Full
}
