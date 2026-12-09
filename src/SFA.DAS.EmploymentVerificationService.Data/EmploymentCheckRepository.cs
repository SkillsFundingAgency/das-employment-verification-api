using Microsoft.EntityFrameworkCore;
using SFA.DAS.EmploymentVerificationService.Application.Models;
using SFA.DAS.EmploymentVerificationService.Application.Persistence;
using SFA.DAS.EmploymentVerificationService.Messages.Learner.Events;
using SFA.DAS.EmploymentVerificationService.Models;
using EmploymentCheckStatus = SFA.DAS.EmploymentVerificationService.Models.EmploymentCheckStatus;

namespace SFA.DAS.EmploymentVerificationService.Data;

public class EmploymentCheckRepository(EmploymentVerificationDbContext context) : IEmploymentCheckRepository
{
    public Task<bool> VerificationExists(Guid externalCorrelationId, CancellationToken cancellationToken)
    {
        return context.LearnerEmploymentVerifications
            .AsNoTracking()
            .AnyAsync(verification => verification.Detail.ExternalCorrelationId == externalCorrelationId, cancellationToken);
    }

    public async Task SaveVerificationAsync(LearnerEmploymentVerification verification, CancellationToken cancellationToken)
    {
        context.LearnerEmploymentVerifications.Add(verification);
        await context.SaveChangesAsync(cancellationToken);
    }

    public Task<LearnerEmploymentVerification?> GetVerificationForCheckAsync(Guid checkCorrelationId, CancellationToken cancellationToken)
    {
        return context.LearnerEmploymentVerifications
            .AsTracking()
            .Include(verification => verification.Detail)
            .Include(verification => verification.LearnerEmploymentChecks
                .Where(check => check.Detail.CheckCorrelationId == checkCorrelationId))
                .ThenInclude(check => check.Detail)
            .SingleOrDefaultAsync(verification => verification.LearnerEmploymentChecks
                .Any(check => check.Detail.CheckCorrelationId == checkCorrelationId), cancellationToken);
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken) =>
        context.SaveChangesAsync(cancellationToken);

    public Task<VerifyNotEmployedFailed?> GetTerminalFailureForCheckAsync(Guid checkCorrelationId,
        CancellationToken cancellationToken) =>
        TerminalFailures(LatestFailedChecks().Where(check => check.Detail.CheckCorrelationId == checkCorrelationId))
            .SingleOrDefaultAsync(cancellationToken);

    public Task<VerifyNotEmployedFailed?> GetTerminalFailureForInitialRequestAsync(Guid externalCorrelationId,
        CancellationToken cancellationToken) =>
        TerminalFailures(LatestFailedChecks(), initialRequestCorrelationId: externalCorrelationId)
            .SingleOrDefaultAsync(cancellationToken);

    private IQueryable<VerifyNotEmployedFailed> TerminalFailures(IQueryable<LearnerEmploymentCheck> checks,
        Guid? initialRequestCorrelationId = null)
    {
        var verifications = context.Set<EmploymentVerification>()
            .Where(verification => verification.Status == EmploymentVerificationStatus.Failed);
        if (initialRequestCorrelationId is { } correlationId)
        {
            verifications = verifications.Where(verification =>
                verification.ExternalCorrelationId == correlationId && verification.RetryCount == 0);
        }

        return from verification in verifications
               join learner in context.LearnerEmploymentVerifications on verification.Id equals learner.EmploymentVerificationId
               join check in checks on verification.Id equals check.LearnerEmploymentVerificationId
               select new VerifyNotEmployedFailed
               {
                   CorrelationId = verification.ExternalCorrelationId,
                   ULN = learner.UniqueLearnerNumber,
                   ApprenticeshipId = learner.ApprenticeshipId,
                   EmployerAccountIdentifier = learner.EmployerAccountId,
                   FailureReason = check.Detail.FailureReason ?? string.Empty
               };
    }

    public async Task<IReadOnlyList<EmploymentCheckRetryCandidate>> GetDueRetriesAsync(
        DateTime utcNow, byte maximumRetries, int batchSize, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);

        return await RetryCandidates(DueVerifications(utcNow, maximumRetries), LatestFailedChecks())
            .Take(batchSize)
            .ToListAsync(cancellationToken);
    }

    public async Task<EmploymentCheckRequest?> TryClaimRetryAsync(
        long verificationId, Guid failedCheckCorrelationId, DateTime utcNow, byte maximumRetries,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var failedChecks = LatestFailedChecks().Where(check =>
            check.Detail.CheckCorrelationId == failedCheckCorrelationId);

        var claimed = await DueVerifications(utcNow, maximumRetries)
            .Where(verification => verification.Id == verificationId
                && failedChecks.Any(check => check.LearnerEmploymentVerificationId == verification.Id))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(verification => verification.Status, EmploymentVerificationStatus.RetryInProgress)
                .SetProperty(verification => verification.RetryCount, verification => (byte)(verification.RetryCount + 1))
                .SetProperty(verification => verification.NextRetryTime, (DateTime?)null)
                .SetProperty(verification => verification.FailureReason, (string?)null), cancellationToken);

        if (claimed == 0)
        {
            return null;
        }

        var source = await RetryCandidates(
                context.Set<EmploymentVerification>().Where(verification => verification.Id == verificationId), failedChecks)
            .SingleAsync(cancellationToken);
        var newCheck = new EmploymentCheck
        {
            CheckCorrelationId = Guid.NewGuid(),
            StartDate = source.StartDate,
            EndDate = source.EndDate,
            Reference = source.Reference,
            RequestTime = utcNow,
            Status = (byte)EmploymentCheckStatus.InProgress
        };
        var retry = new LearnerEmploymentCheck
        {
            LearnerEmploymentVerificationId = verificationId,
            UniqueLearnerNumber = source.UniqueLearnerNumber,
            EmployerAccountId = source.EmployerAccountId,
            Detail = newCheck
        };

        context.LearnerEmploymentChecks.Add(retry);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            // A rolled-back attempt must not be inserted by a later save in this scope.
            context.Entry(retry).State = EntityState.Detached;
            context.Entry(newCheck).State = EntityState.Detached;
        }

        return new EmploymentCheckRequest(
            newCheck.CheckCorrelationId,
            source.UniqueLearnerNumber,
            source.EmployerAccountId,
            source.ApprenticeshipId,
            source.Reference,
            source.StartDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            source.EndDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            source.RetryCount + 1,
            newCheck.Status,
            utcNow);
    }

    public async Task<bool> TryRecordRegistrationAcceptedAsync(Guid checkCorrelationId, CancellationToken cancellationToken)
    {
        var updated = await VerificationsWithActiveCheck(checkCorrelationId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(verification => verification.Status, EmploymentVerificationStatus.InProgress),
                cancellationToken);

        return updated == 1;
    }

    public async Task<bool> TryRecordCheckSuccessAsync(Guid checkCorrelationId, bool employed, DateTime utcNow,
        CancellationToken cancellationToken)
    {
        var checkStatus = employed ? EmploymentCheckStatus.Employed : EmploymentCheckStatus.NotEmployed;
        var verificationStatus = employed ? EmploymentVerificationStatus.Employed : EmploymentVerificationStatus.NotEmployed;
        var updated = await TryRecordCheckOutcomeAsync(checkCorrelationId, checkStatus, null, utcNow,
            active => active.ExecuteUpdateAsync(setters => setters
                .SetProperty(verification => verification.Status, verificationStatus)
                .SetProperty(verification => verification.FailureReason, (string?)null)
                .SetProperty(verification => verification.NextRetryTime, (DateTime?)null), cancellationToken),
            cancellationToken);

        if (updated)
        {
            return true;
        }

        // A redelivery after SQL commit must still be able to publish the same result.
        return await LatestChecks().AnyAsync(check => check.Detail.CheckCorrelationId == checkCorrelationId
            && check.Detail.Status == (byte)checkStatus
            && context.Set<EmploymentVerification>().Any(verification =>
                verification.Id == check.LearnerEmploymentVerificationId && verification.Status == verificationStatus),
            cancellationToken);
    }

    public Task<bool> TryRecordCheckFailureAsync(Guid checkCorrelationId, string? failureReason, DateTime utcNow,
        DateTime? nextRetryTime, byte maximumRetries, CancellationToken cancellationToken)
    {
        if (failureReason is { Length: > 200 })
        {
            failureReason = failureReason[..200];
        }

        return TryRecordCheckOutcomeAsync(checkCorrelationId, EmploymentCheckStatus.Failed, failureReason, utcNow,
            active => active.ExecuteUpdateAsync(setters =>
            {
                setters.SetProperty(verification => verification.FailureReason, failureReason);
                if (nextRetryTime is { } retryAt)
                {
                    setters
                        .SetProperty(verification => verification.Status,
                            verification => verification.RetryCount < maximumRetries
                                ? EmploymentVerificationStatus.AwaitingRetry
                                : EmploymentVerificationStatus.Failed)
                        .SetProperty(verification => verification.NextRetryTime,
                            verification => verification.RetryCount < maximumRetries ? retryAt : (DateTime?)null);
                }
                else
                {
                    setters
                        .SetProperty(verification => verification.Status, EmploymentVerificationStatus.Failed)
                        .SetProperty(verification => verification.NextRetryTime, (DateTime?)null);
                }
            }, cancellationToken), cancellationToken);
    }

    private async Task<bool> TryRecordCheckOutcomeAsync(Guid checkCorrelationId, EmploymentCheckStatus status,
        string? failureReason, DateTime utcNow, Func<IQueryable<EmploymentVerification>, Task<int>> updateVerification,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var updated = await updateVerification(VerificationsWithActiveCheck(checkCorrelationId));

        if (updated != 1)
        {
            return false;
        }

        var updatedCheck = await context.Set<EmploymentCheck>()
            .Where(check => check.CheckCorrelationId == checkCorrelationId
                && check.Status == (byte)EmploymentCheckStatus.InProgress)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(check => check.Status, (byte)status)
                .SetProperty(check => check.FailureReason, failureReason)
                .SetProperty(check => check.ResponseTime, utcNow), cancellationToken);

        if (updatedCheck != 1)
        {
            return false;
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private IQueryable<EmploymentCheckRetryCandidate> RetryCandidates(
        IQueryable<EmploymentVerification> verifications, IQueryable<LearnerEmploymentCheck> checks) =>
        from verification in verifications
        join learner in context.LearnerEmploymentVerifications on verification.Id equals learner.EmploymentVerificationId
        join check in checks on verification.Id equals check.LearnerEmploymentVerificationId
        orderby verification.NextRetryTime, verification.Id
        select new EmploymentCheckRetryCandidate(verification.Id, verification.ExternalCorrelationId,
            check.Detail.CheckCorrelationId, check.UniqueLearnerNumber, check.EmployerAccountId,
            learner.ApprenticeshipId, check.Detail.StartDate, check.Detail.EndDate, check.Detail.Reference,
            verification.RetryCount);

    // The highest link ID identifies the newest attempt even if request times are equal.
    private IQueryable<LearnerEmploymentCheck> LatestChecks() =>
        context.LearnerEmploymentChecks.Where(check => !context.LearnerEmploymentChecks.Any(later =>
            later.LearnerEmploymentVerificationId == check.LearnerEmploymentVerificationId && later.Id > check.Id));

    private IQueryable<LearnerEmploymentCheck> LatestFailedChecks() =>
        LatestChecks().Where(check => check.Detail.Status == (byte)EmploymentCheckStatus.Failed);

    private IQueryable<EmploymentVerification> DueVerifications(DateTime utcNow, byte maximumRetries) =>
        context.Set<EmploymentVerification>().Where(verification =>
            verification.Status == EmploymentVerificationStatus.AwaitingRetry
            && verification.NextRetryTime <= utcNow
            && verification.RetryCount < maximumRetries);

    private IQueryable<EmploymentVerification> VerificationsWithActiveCheck(Guid checkCorrelationId)
    {
        var activeChecks = LatestChecks().Where(check => check.Detail.CheckCorrelationId == checkCorrelationId
            && check.Detail.Status == (byte)EmploymentCheckStatus.InProgress);

        return context.Set<EmploymentVerification>().Where(verification =>
            (verification.Status == EmploymentVerificationStatus.InProgress
                || verification.Status == EmploymentVerificationStatus.RetryInProgress)
            && activeChecks.Any(check => check.LearnerEmploymentVerificationId == verification.Id));
    }
}
