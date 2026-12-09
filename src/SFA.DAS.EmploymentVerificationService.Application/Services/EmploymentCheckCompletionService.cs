using Microsoft.Extensions.Logging;
using SFA.DAS.EmploymentVerificationService.Application.Models;
using SFA.DAS.EmploymentVerificationService.Application.Persistence;
using SFA.DAS.EmploymentVerificationService.Messages.Learner.Events;

namespace SFA.DAS.EmploymentVerificationService.Application.Services;

public sealed class EmploymentCheckCompletionService(
    IEmploymentCheckRepository repository,
    IMessagePublisher publisher,
    TimeProvider timeProvider,
    EmploymentCheckRetryOptions retryOptions,
    ILogger<EmploymentCheckCompletionService> logger) : IEmploymentCheckCompletionService
{
    public async Task ProcessAsync(EmploymentCheckResult result, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var responseTime = timeProvider.GetUtcNow().UtcDateTime;

        if (result.EmploymentResult is not { } employed || !string.IsNullOrEmpty(result.ErrorType))
        {
            var failureReason = string.IsNullOrWhiteSpace(result.ErrorType) ? "Missing or invalid employment check result" : result.ErrorType;
            var recorded = await repository.TryRecordCheckFailureAsync(result.CorrelationId, failureReason, responseTime,
                responseTime.AddDays(retryOptions.DelayDays), retryOptions.MaximumRetries, cancellationToken);
            logger.LogInformation("Employment check failure for {CorrelationId}. Applied {Applied}", result.CorrelationId, recorded);
            // A redelivered result can recover a publication that failed after the SQL commit.
            if (await repository.GetTerminalFailureForCheckAsync(result.CorrelationId, cancellationToken) is { } failure)
            {
                await publisher.PublishAsync(failure, cancellationToken);
            }
            return;
        }

        if (!await repository.TryRecordCheckSuccessAsync(result.CorrelationId, employed, responseTime, cancellationToken))
        {
            logger.LogInformation("No current matching employment check result for {CorrelationId}", result.CorrelationId);
            return;
        }

        var verification = await repository.GetVerificationForCheckAsync(result.CorrelationId, cancellationToken)
            ?? throw new InvalidOperationException("The saved employment check could not be loaded for publication.");

        await publisher.PublishAsync(new VerifyNotEmployedCompleted
        {
            CorrelationId = verification.Detail.ExternalCorrelationId,
            ULN = verification.UniqueLearnerNumber,
            ApprenticeshipId = verification.ApprenticeshipId,
            EmployerAccountIdentifier = verification.EmployerAccountId,
            NotEmployed = !employed
        }, cancellationToken);
        logger.LogInformation("VerifyNotEmployedCompleted event published for {CorrelationId}", result.CorrelationId);
    }
}
