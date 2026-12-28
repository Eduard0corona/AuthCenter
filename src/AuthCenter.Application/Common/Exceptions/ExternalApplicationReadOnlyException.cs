namespace AuthCenter.Application.Common.Exceptions;

/// <summary>The administration console or SCIM tried to change an application that an organization owns.</summary>
public sealed class ExternalApplicationReadOnlyException()
    : Exception("This application belongs to an organization and is read-only here. Only the organization's administrators can change it.");
