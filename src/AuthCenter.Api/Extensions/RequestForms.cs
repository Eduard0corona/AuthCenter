namespace AuthCenter.Api.Extensions;

public static class RequestForms
{
    /// <summary>
    /// Reads a form post. One that cannot be read (too many or too long fields, malformed parts) is the
    /// caller's error, answered with 400, not a failure of the server.
    /// </summary>
    public static async Task<IFormCollection> ReadFormOrRejectAsync(this HttpRequest request, CancellationToken ct)
    {
        try
        {
            return await request.ReadFormAsync(ct);
        }
        catch (InvalidDataException exception)
        {
            throw new BadHttpRequestException("The form could not be read.", exception);
        }
    }
}
