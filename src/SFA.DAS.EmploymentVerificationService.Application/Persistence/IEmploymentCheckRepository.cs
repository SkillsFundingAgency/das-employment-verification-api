using SFA.DAS.EmploymentVerificationService.Application.Models;
using SFA.DAS.EmploymentVerificationService.Messages.Learner.Events;
using SFA.DAS.EmploymentVerificationService.Models;

namespace SFA.DAS.EmploymentVerificationService.Application.Persistence;

public interface IEmploymentCheckRepository
{
    Task<bool> VerificationExists(Guid externalCorrelationId, CancellationToken cancellationToken);
    Task SaveVerificationAsync(LearnerEmploymentVerification verification, CancellationToken cancellationToken);
    Task<LearnerEmploymentVerification?> GetVerificationForCheckAsync(Guid checkCorrelationId, CancellationToken cancellationToken);
    Task SaveChangesAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<EmploymentCheckRetryCandidate>> GetDueRetriesAsync(
        DateTime utcNow, byte maximumRetries, int batchSize, CancellationToken cancellationToken);

    Task<EmploymentCheckRequest?> TryClaimRetryAsync(
        long verificationId, Guid failedCheckCorrelationId, DateTime utcNow, byte maximumRetries,
        CancellationToken cancellationToken);

    Task<bool> TryRecordRegistrationAcceptedAsync(Guid checkCorrelationId, CancellationToken cancellationToken);

    /// <summary>
    /// Records a successful result for the active attempt or recognizes an already saved
    /// matching result so publication can be retried on redelivery.
    /// </summary>
    Task<bool> TryRecordCheckSuccessAsync(Guid checkCorrelationId, bool employed, DateTime utcNow,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records failure for the active attempt. A null next retry time, or exhaustion of the
    /// supplied retry budget, makes the verification terminal.
    /// </summary>
    Task<bool> TryRecordCheckFailureAsync(Guid checkCorrelationId, string? failureReason, DateTime utcNow,
        DateTime? nextRetryTime, byte maximumRetries, CancellationToken cancellationToken);

    Task<VerifyNotEmployedFailed?> GetTerminalFailureForCheckAsync(Guid checkCorrelationId, CancellationToken cancellationToken);
    Task<VerifyNotEmployedFailed?> GetTerminalFailureForInitialRequestAsync(Guid externalCorrelationId, CancellationToken cancellationToken);
}
