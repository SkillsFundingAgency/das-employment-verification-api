namespace SFA.DAS.EmploymentVerificationService.Application.Persistence;

public sealed record EmploymentCheckRetryCandidate(
    long VerificationId,
    Guid ExternalCorrelationId,
    Guid FailedCheckCorrelationId,
    long UniqueLearnerNumber,
    long EmployerAccountId,
    long ApprenticeshipId,
    DateOnly StartDate,
    DateOnly EndDate,
    string? Reference,
    byte RetryCount);
