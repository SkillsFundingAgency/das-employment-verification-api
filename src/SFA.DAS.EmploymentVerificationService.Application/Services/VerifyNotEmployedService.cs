using Microsoft.Extensions.Logging;
using SFA.DAS.EmploymentVerificationService.Application.Mapping;
using SFA.DAS.EmploymentVerificationService.Application.Persistence;
using SFA.DAS.EmploymentVerificationService.Messages.Learner.Commands;
using SFA.DAS.EmploymentVerificationService.Models;

namespace SFA.DAS.EmploymentVerificationService.Application.Services;

public sealed class VerifyNotEmployedService(
    IEmploymentCheckRepository repository,
    EmploymentCheckRequestFactory requestFactory,
    IEmploymentCheckClient client,
    IMessagePublisher publisher,
    EmploymentCheckRetryOptions retryOptions,
    TimeProvider timeProvider,
    ILogger<VerifyNotEmployedService> logger) : IVerifyNotEmployedService
{
    public async Task ProcessAsync(VerifyNotEmployed command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (await repository.VerificationExists(command.CorrelationId, cancellationToken))
        {
            if (await repository.GetTerminalFailureForInitialRequestAsync(command.CorrelationId, cancellationToken) is { } failure)
            {
                await publisher.PublishAsync(failure, cancellationToken);
                return;
            }

            logger.LogInformation("Existing request ignored for {CorrelationId}", command.CorrelationId);
            return;
        }

        var durationInDays = command.DurationInDays == 0 ? 30 : command.DurationInDays;
        var request = requestFactory.Create(command, Guid.NewGuid(), durationInDays);
        var startDate = DateOnly.FromDateTime(request.StartDate);
        var verification = new LearnerEmploymentVerification
        {
            Detail = new EmploymentVerification
            {
                ExternalCorrelationId = command.CorrelationId,
                StartDate = startDate,
                DurationInDays = durationInDays,
                Reference = command.Reference,
                Type = EmploymentVerificationType.NonEmployment,
                Status = EmploymentVerificationStatus.InProgress
            },
            UniqueLearnerNumber = command.ULN,
            EmployerAccountId = command.EmployerAccountIdentifier,
            ApprenticeshipId = command.ApprenticeshipId,
            LearnerEmploymentChecks =
            [
                new LearnerEmploymentCheck
                {
                    UniqueLearnerNumber = command.ULN,
                    EmployerAccountId = command.EmployerAccountIdentifier,
                    Detail = new EmploymentCheck
                    {
                        CheckCorrelationId = request.CorrelationId,
                        StartDate = startDate,
                        EndDate = DateOnly.FromDateTime(request.EndDate),
                        Reference = request.Reference,
                        RequestTime = request.CreatedOn,
                        Status = request.Status
                    }
                }
            ]
        };

        await repository.SaveVerificationAsync(verification, cancellationToken);
        logger.LogInformation("New request persisted for {CorrelationId}", command.CorrelationId);
        try
        {
            await client.SendAsync(request, cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            var reason = EmploymentCheckRegistrationFailure.Describe(exception);
            var now = timeProvider.GetUtcNow().UtcDateTime;
            var recorded = await repository.TryRecordCheckFailureAsync(request.CorrelationId, reason, now,
                now.AddDays(retryOptions.DelayDays), retryOptions.MaximumRetries, cancellationToken);
            logger.LogWarning("Registration failure for check {CheckCorrelationId}. Reason {FailureReason}. Applied {Applied}",
                request.CorrelationId, reason, recorded);
            if (recorded && await repository.GetTerminalFailureForCheckAsync(request.CorrelationId, cancellationToken) is { } failure)
            {
                await publisher.PublishAsync(failure, cancellationToken);
            }
            return;
        }

        logger.LogInformation("Employment Check API submission completed for {CorrelationId}", command.CorrelationId);
    }
}
