namespace SFA.DAS.EmploymentVerificationService.Application.Services;

internal static class EmploymentCheckRegistrationFailure
{
    public static string Describe(Exception exception)
    {
        // Keep response bodies and arbitrary exception messages out of persisted diagnostics.
        var reason = exception switch
        {
            HttpRequestException { StatusCode: { } status } => $"Registration failed (HTTP {(int)status})",
            HttpRequestException httpException => $"Registration failed ({httpException.HttpRequestError})",
            _ => $"Registration failed ({exception.GetType().Name})"
        };

        return reason.Length > 200 ? reason[..200] : reason;
    }
}
