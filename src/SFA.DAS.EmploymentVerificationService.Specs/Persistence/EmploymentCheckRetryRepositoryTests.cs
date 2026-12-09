using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using SFA.DAS.EmploymentVerificationService.Application.Models;
using SFA.DAS.EmploymentVerificationService.Application.Services;
using SFA.DAS.EmploymentVerificationService.Data;
using SFA.DAS.EmploymentVerificationService.Models;
using Check = SFA.DAS.EmploymentVerificationService.Models.EmploymentCheck;
using CheckStatus = SFA.DAS.EmploymentVerificationService.Models.EmploymentCheckStatus;
using VerificationStatus = SFA.DAS.EmploymentVerificationService.Models.EmploymentVerificationStatus;

namespace SFA.DAS.EmploymentVerificationService.Specs.Persistence;

[NonParallelizable]
[Category("SqlRepository")]
public sealed class EmploymentCheckRetryRepositoryTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
    private const byte MaximumRetries = 3;
    private DbContextOptions<EmploymentVerificationDbContext> options = null!;
    private bool databaseCreated;

    [OneTimeSetUp]
    public async Task CreateDatabase()
    {
        var serverConnection = Environment.GetEnvironmentVariable("EvsRepositoryTestSqlConnection");
        if (string.IsNullOrWhiteSpace(serverConnection))
        {
            Assert.Ignore("Set EvsRepositoryTestSqlConnection to a test SQL Server with permission to create a temporary database.");
        }

        var databaseName = $"EvsRetryTests_{Guid.NewGuid():N}";
        var connection = new SqlConnectionStringBuilder(serverConnection)
        {
            InitialCatalog = databaseName,
            Pooling = false
        };
        options = new DbContextOptionsBuilder<EmploymentVerificationDbContext>()
            .UseSqlServer(connection.ConnectionString)
            .Options;

        connection.InitialCatalog = "master";
        await using var master = new SqlConnection(connection.ConnectionString);
        await master.OpenAsync();
        await using var createDatabase = new SqlCommand($"CREATE DATABASE [{databaseName}]", master);
        await createDatabase.ExecuteNonQueryAsync();
        databaseCreated = true;

        await using var database = OpenContext();
        foreach (var script in new[]
        {
            "EVS", "EVS.VerificationType", "EVS.VerificationStatus", "EVS.EmploymentVerification",
            "EVS.EmploymentCheckStatus", "EVS.EmploymentCheck", "EVS.LearnerEmploymentVerification",
            "EVS.LearnerEmploymentCheck", "CheckType", "CommitmentStatus", "PaymentStatus", "ApprovalsStatus",
            "PostDeploymentScript", "PostDeploymentScript"
        })
        {
            var path = Path.Combine(AppContext.BaseDirectory, "RetryTestSchema", script + ".sql");
            var sql = await File.ReadAllTextAsync(path);
            foreach (var batch in Regex.Split(sql, @"(?im)^[ \t]*GO[ \t]*\r?$").Where(batch => !string.IsNullOrWhiteSpace(batch)))
            {
                await database.Database.ExecuteSqlRawAsync(batch);
            }
        }
    }

    [OneTimeTearDown]
    public async Task DropDatabase()
    {
        if (databaseCreated)
        {
            await using var database = OpenContext();
            await database.Database.EnsureDeletedAsync();
        }
    }

    [SetUp]
    public async Task ClearTestRows()
    {
        await using var database = OpenContext();
        await database.LearnerEmploymentChecks.ExecuteDeleteAsync();
        await database.Set<Check>().ExecuteDeleteAsync();
        await database.LearnerEmploymentVerifications.ExecuteDeleteAsync();
        await database.Set<EmploymentVerification>().ExecuteDeleteAsync();
    }

    [Test]
    public async Task DueRetriesReturnsContextInDueTimeAndIdOrderWithinBatchLimit()
    {
        var due = await InsertVerification(VerificationStatus.AwaitingRetry, Now);
        var overdue = await InsertVerification(VerificationStatus.AwaitingRetry, Now.AddMinutes(-1), retryCount: 2);
        var alsoDue = await InsertVerification(VerificationStatus.AwaitingRetry, Now);
        var future = await InsertVerification(VerificationStatus.AwaitingRetry, Now.AddMinutes(1));
        await InsertVerification(VerificationStatus.AwaitingRetry);
        var exhausted = await InsertVerification(VerificationStatus.AwaitingRetry, Now, retryCount: MaximumRetries);
        await InsertVerification(VerificationStatus.InProgress, Now);
        await InsertVerification(VerificationStatus.Employed, Now);

        await using var database = OpenContext();
        var repository = new EmploymentCheckRepository(database);
        var first = (await repository.GetDueRetriesAsync(Now, MaximumRetries, 1, default)).Single();
        var check = overdue.LearnerEmploymentChecks.Single().Detail;
        Assert.That(first, Is.EqualTo(new SFA.DAS.EmploymentVerificationService.Application.Persistence.EmploymentCheckRetryCandidate(
            overdue.EmploymentVerificationId, overdue.Detail.ExternalCorrelationId, check.CheckCorrelationId,
            overdue.UniqueLearnerNumber, overdue.EmployerAccountId, overdue.ApprenticeshipId,
            check.StartDate, check.EndDate, check.Reference, 2)));
        Assert.That((await repository.GetDueRetriesAsync(Now, MaximumRetries, 10, default)).Select(candidate => candidate.VerificationId),
            Is.EqualTo(new[] { overdue.EmploymentVerificationId, due.EmploymentVerificationId, alsoDue.EmploymentVerificationId }));
        Assert.That(await Claim(repository, future), Is.Null);
        Assert.That(await Claim(repository, exhausted), Is.Null);
    }

    [Test]
    public async Task ConcurrentClaimsCreateOneNewCheckAndPreserveTheOriginalContext()
    {
        var original = await InsertVerification(VerificationStatus.AwaitingRetry, Now);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<EmploymentCheckRequest?> CompeteForClaim()
        {
            await using var database = OpenContext();
            await start.Task;
            return await Claim(new EmploymentCheckRepository(database), original);
        }

        var claims = new[] { CompeteForClaim(), CompeteForClaim() };
        start.SetResult();
        var winner = (await Task.WhenAll(claims)).Single(check => check is not null)!;
        var after = await LoadVerification(original.EmploymentVerificationId);
        var previous = after.LearnerEmploymentChecks.Single(check => check.Detail.CheckCorrelationId == CorrelationId(original));
        var retry = after.LearnerEmploymentChecks.Single(check => check.Detail.CheckCorrelationId == winner.CorrelationId);

        Assert.Multiple(() =>
        {
            Assert.That(after.Detail.Status, Is.EqualTo(VerificationStatus.RetryInProgress));
            Assert.That(after.Detail.RetryCount, Is.EqualTo(1));
            Assert.That(after.Detail.NextRetryTime, Is.Null);
            Assert.That(after.Detail.ExternalCorrelationId, Is.EqualTo(original.Detail.ExternalCorrelationId));
            Assert.That(after.LearnerEmploymentChecks, Has.Count.EqualTo(2));
            Assert.That(previous.Detail.Status, Is.EqualTo((byte)CheckStatus.Failed));
            Assert.That(previous.Detail.FailureReason, Is.EqualTo("Original failure"));
            Assert.That(retry.Detail.CheckCorrelationId, Is.Not.EqualTo(Guid.Empty).And.Not.EqualTo(previous.Detail.CheckCorrelationId));
            Assert.That(retry.Detail.Status, Is.EqualTo((byte)CheckStatus.InProgress));
            Assert.That(retry.Detail.RequestTime, Is.EqualTo(Now));
            Assert.That(retry.Detail.ResponseTime, Is.Null);
            Assert.That(retry.Detail.StartDate, Is.EqualTo(previous.Detail.StartDate));
            Assert.That(retry.Detail.EndDate, Is.EqualTo(previous.Detail.EndDate));
            Assert.That(retry.Detail.Reference, Is.EqualTo(previous.Detail.Reference));
            Assert.That(retry.LearnerEmploymentVerificationId, Is.EqualTo(original.EmploymentVerificationId));
            Assert.That(winner.ULN, Is.EqualTo(original.UniqueLearnerNumber));
            Assert.That(winner.EmployerAccountIdentifier, Is.EqualTo(original.EmployerAccountId));
            Assert.That(winner.ApprenticeshipId, Is.EqualTo(original.ApprenticeshipId));
            Assert.That(winner.NumberOfAttempts, Is.EqualTo(2));
        });
    }

    [Test]
    public async Task LinkInsertFailureRollsBackClaimAndNewCheck()
    {
        var original = await InsertVerification(VerificationStatus.AwaitingRetry, Now);
        await using var database = OpenContext();
        var repository = new EmploymentCheckRepository(database);
        await database.Database.ExecuteSqlRawAsync(
            "ALTER TABLE EVS.LearnerEmploymentCheck WITH NOCHECK ADD CONSTRAINT CK_RejectRetryTestLink CHECK (ULN <> 1234567890)");
        try
        {
            Assert.ThrowsAsync<DbUpdateException>(async () => await Claim(repository, original));
            await repository.SaveChangesAsync(default);

            var after = await LoadVerification(original.EmploymentVerificationId);
            Assert.That(after.Detail.Status, Is.EqualTo(VerificationStatus.AwaitingRetry));
            Assert.That(after.Detail.RetryCount, Is.Zero);
            Assert.That(after.Detail.NextRetryTime, Is.EqualTo(Now));
            Assert.That(after.LearnerEmploymentChecks, Has.Count.EqualTo(1));
            Assert.That(await database.Set<Check>().CountAsync(), Is.EqualTo(1));
        }
        finally
        {
            await database.Database.ExecuteSqlRawAsync("ALTER TABLE EVS.LearnerEmploymentCheck DROP CONSTRAINT CK_RejectRetryTestLink");
        }

        Assert.That(await Claim(repository, original), Is.Not.Null);
    }

    [TestCase(VerificationStatus.Employed)]
    [TestCase(VerificationStatus.NotEmployed)]
    [TestCase(VerificationStatus.Failed)]
    public async Task TerminalOutcomesRejectUpdates(VerificationStatus status)
    {
        var original = await InsertVerification(status, checkStatus: CheckStatus.InProgress);
        await using var database = OpenContext();
        var repository = new EmploymentCheckRepository(database);

        Assert.That(await repository.TryRecordRegistrationAcceptedAsync(CorrelationId(original), default), Is.False);
        Assert.That(await repository.TryRecordCheckFailureAsync(CorrelationId(original), "Late failure", Now, Now, MaximumRetries, default), Is.False);
        var after = await LoadVerification(original.EmploymentVerificationId);
        Assert.That(after.Detail.Status, Is.EqualTo(status));
        Assert.That(after.LearnerEmploymentChecks.Single().Detail.Status, Is.EqualTo((byte)CheckStatus.InProgress));
    }

    [TestCase(0, MaximumRetries, true, VerificationStatus.AwaitingRetry)]
    [TestCase(MaximumRetries, MaximumRetries, true, VerificationStatus.Failed)]
    [TestCase(1, 1, true, VerificationStatus.Failed)]
    [TestCase(0, 0, true, VerificationStatus.Failed)]
    [TestCase(0, MaximumRetries, false, VerificationStatus.Failed)]
    public async Task FailurePersistsTheReasonAndSchedulesOnlyWhenPermitted(byte retryCount, byte maximumRetries, bool schedule,
        VerificationStatus expectedStatus)
    {
        var original = await InsertVerification(VerificationStatus.InProgress, retryCount: retryCount, checkStatus: CheckStatus.InProgress);
        await using var database = OpenContext();
        var repository = new EmploymentCheckRepository(database);
        var reason = new string('x', 201);
        var due = Now.AddMinutes(5);

        Assert.That(await repository.TryRecordCheckFailureAsync(CorrelationId(original), reason, Now, schedule ? due : null, maximumRetries, default),
            Is.True);
        Assert.That(await repository.TryRecordRegistrationAcceptedAsync(CorrelationId(original), default), Is.False);

        var after = await LoadVerification(original.EmploymentVerificationId);
        var check = after.LearnerEmploymentChecks.Single().Detail;
        Assert.Multiple(() =>
        {
            Assert.That(after.Detail.Status, Is.EqualTo(expectedStatus));
            Assert.That(after.Detail.ExternalCorrelationId, Is.EqualTo(original.Detail.ExternalCorrelationId));
            Assert.That(after.Detail.RetryCount, Is.EqualTo(retryCount));
            Assert.That(after.Detail.NextRetryTime, Is.EqualTo(expectedStatus == VerificationStatus.AwaitingRetry ? due : (DateTime?)null));
            Assert.That(after.Detail.FailureReason, Is.EqualTo(reason[..200]));
            Assert.That(check.Status, Is.EqualTo((byte)CheckStatus.Failed));
            Assert.That(check.CheckCorrelationId, Is.EqualTo(CorrelationId(original)));
            Assert.That(check.FailureReason, Is.EqualTo(reason[..200]));
            Assert.That(check.ResponseTime, Is.EqualTo(Now));
        });
    }

    [Test]
    public async Task OlderAttemptCannotOverwriteTheCurrentRetry()
    {
        var original = await InsertVerification(VerificationStatus.AwaitingRetry, Now);
        await using var database = OpenContext();
        var repository = new EmploymentCheckRepository(database);
        var retry = await Claim(repository, original);

        Assert.That(await repository.TryRecordCheckSuccessAsync(CorrelationId(original), true, Now, default), Is.False);
        Assert.That(await repository.TryRecordCheckFailureAsync(CorrelationId(original), "Late failure", Now,
            Now, MaximumRetries, default), Is.False);
        Assert.That(await repository.TryRecordCheckSuccessAsync(retry!.CorrelationId, true, Now, default), Is.True);
    }

    [TestCase(true, VerificationStatus.Employed, CheckStatus.Employed)]
    [TestCase(false, VerificationStatus.NotEmployed, CheckStatus.NotEmployed)]
    public async Task MatchingSuccessfulCompletionCanReplayWithoutChangingTheStoredOutcome(bool employed,
        VerificationStatus parentStatus, CheckStatus checkStatus)
    {
        var original = await InsertVerification(VerificationStatus.InProgress, Now, checkStatus: CheckStatus.InProgress);
        var correlationId = CorrelationId(original);
        await using var database = OpenContext();
        var repository = new EmploymentCheckRepository(database);

        Assert.That(await repository.TryRecordCheckSuccessAsync(correlationId, employed, Now, default), Is.True);
        Assert.That(await repository.TryRecordCheckSuccessAsync(correlationId, employed, Now.AddMinutes(1), default), Is.True);
        Assert.That(await repository.TryRecordCheckSuccessAsync(correlationId, !employed, Now, default), Is.False);
        Assert.That(await repository.TryRecordCheckFailureAsync(correlationId, "Late failure", Now,
            Now, MaximumRetries, default), Is.False);
        Assert.That(await repository.TryRecordRegistrationAcceptedAsync(correlationId, default), Is.False);
        Assert.That(await repository.GetDueRetriesAsync(Now.AddDays(30), MaximumRetries, 10, default), Is.Empty);

        var after = await LoadVerification(original.EmploymentVerificationId);
        var check = after.LearnerEmploymentChecks.Single().Detail;
        Assert.That(after.Detail.Status, Is.EqualTo(parentStatus));
        Assert.That(after.Detail.NextRetryTime, Is.Null);
        Assert.That(after.Detail.FailureReason, Is.Null);
        Assert.That(after.Detail.ExternalCorrelationId, Is.EqualTo(original.Detail.ExternalCorrelationId));
        Assert.That(check.Status, Is.EqualTo((byte)checkStatus));
        Assert.That(check.ResponseTime, Is.EqualTo(Now));
    }

    [Test]
    public async Task DefaultPolicySchedulesTwoRetriesAndMakesTheThirdFailureTerminal()
    {
        const byte maximumRetries = EmploymentCheckRetryOptions.DefaultMaximumRetries;
        const int delayDays = EmploymentCheckRetryOptions.DefaultDelayDays;
        var original = await InsertVerification(VerificationStatus.InProgress, checkStatus: CheckStatus.InProgress);
        var verificationId = original.EmploymentVerificationId;
        var checkCorrelationId = CorrelationId(original);
        var failureTime = Now;
        await using var database = OpenContext();
        var repository = new EmploymentCheckRepository(database);

        for (var retriesClaimed = 0; retriesClaimed < 2; retriesClaimed++)
        {
            var due = failureTime.AddDays(delayDays);
            Assert.That(await repository.TryRecordCheckFailureAsync(checkCorrelationId, $"Failure {retriesClaimed + 1}",
                failureTime, due, maximumRetries, default), Is.True);

            var scheduled = await LoadVerification(verificationId);
            Assert.That(scheduled.Detail.Status, Is.EqualTo(VerificationStatus.AwaitingRetry));
            Assert.That(scheduled.Detail.NextRetryTime, Is.EqualTo(due));
            Assert.That(scheduled.Detail.RetryCount, Is.EqualTo(retriesClaimed));
            Assert.That(await repository.GetTerminalFailureForCheckAsync(checkCorrelationId, default), Is.Null);
            Assert.That(await repository.GetDueRetriesAsync(due.AddSeconds(-1), maximumRetries, 10, default), Is.Empty);

            var candidate = (await repository.GetDueRetriesAsync(due, maximumRetries, 10, default)).Single();
            var retry = await repository.TryClaimRetryAsync(candidate.VerificationId, candidate.FailedCheckCorrelationId,
                due, maximumRetries, default);
            Assert.That(retry, Is.Not.Null);
            Assert.That(retry!.NumberOfAttempts, Is.EqualTo(retriesClaimed + 2));
            Assert.That(await repository.TryRecordRegistrationAcceptedAsync(checkCorrelationId, default), Is.False);
            checkCorrelationId = retry.CorrelationId;
            Assert.That(await repository.TryRecordRegistrationAcceptedAsync(checkCorrelationId, default), Is.True);

            var accepted = await LoadVerification(verificationId);
            var currentCheck = accepted.LearnerEmploymentChecks.Single(check => check.Detail.CheckCorrelationId == checkCorrelationId).Detail;
            Assert.That(accepted.Detail.Status, Is.EqualTo(VerificationStatus.InProgress));
            Assert.That(accepted.Detail.RetryCount, Is.EqualTo(retriesClaimed + 1));
            Assert.That(currentCheck.RequestTime, Is.EqualTo(due));
            Assert.That(currentCheck.ResponseTime, Is.Null);
            failureTime = due.AddDays(1);
        }

        var possibleNextRetry = failureTime.AddDays(delayDays);
        Assert.That(await repository.TryRecordCheckFailureAsync(checkCorrelationId, "Failure 3", failureTime,
            possibleNextRetry, maximumRetries, default), Is.True);
        Assert.That(await repository.GetDueRetriesAsync(possibleNextRetry, maximumRetries, 10, default), Is.Empty);
        Assert.That(await repository.TryClaimRetryAsync(verificationId, checkCorrelationId, possibleNextRetry,
            maximumRetries, default), Is.Null);

        Assert.That(await repository.TryRecordCheckFailureAsync(checkCorrelationId, "Repeated failure", possibleNextRetry,
            possibleNextRetry, maximumRetries, default), Is.False);
        Assert.That(await repository.GetTerminalFailureForCheckAsync(CorrelationId(original), default), Is.Null);
        Assert.That(await repository.GetTerminalFailureForInitialRequestAsync(original.Detail.ExternalCorrelationId, default), Is.Null);
        var failure = await repository.GetTerminalFailureForCheckAsync(checkCorrelationId, default);
        Assert.That(failure, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(failure!.CorrelationId, Is.EqualTo(original.Detail.ExternalCorrelationId));
            Assert.That(failure.ULN, Is.EqualTo(original.UniqueLearnerNumber));
            Assert.That(failure.ApprenticeshipId, Is.EqualTo(original.ApprenticeshipId));
            Assert.That(failure.EmployerAccountIdentifier, Is.EqualTo(original.EmployerAccountId));
            Assert.That(failure.FailureReason, Is.EqualTo("Failure 3"));
        });

        var terminal = await LoadVerification(verificationId);
        Assert.That(terminal.Detail.Status, Is.EqualTo(VerificationStatus.Failed));
        Assert.That(terminal.Detail.RetryCount, Is.EqualTo(2));
        Assert.That(terminal.Detail.NextRetryTime, Is.Null);
        Assert.That(terminal.LearnerEmploymentChecks.Select(check => check.Detail.Status),
            Is.All.EqualTo((byte)CheckStatus.Failed));
        Assert.That(terminal.LearnerEmploymentChecks.Select(check => check.Detail.FailureReason),
            Is.EquivalentTo(new[] { "Failure 1", "Failure 2", "Failure 3" }));
    }

    [Test]
    public async Task InitialTerminalFailureCanBeLoadedByOriginalRequestCorrelation()
    {
        var original = await InsertVerification(VerificationStatus.InProgress, checkStatus: CheckStatus.InProgress);
        await using var database = OpenContext();
        var repository = new EmploymentCheckRepository(database);
        Assert.That(await repository.GetTerminalFailureForInitialRequestAsync(original.Detail.ExternalCorrelationId, default), Is.Null);

        var reason = new string('x', 201);
        Assert.That(await repository.TryRecordCheckFailureAsync(CorrelationId(original), reason, Now, Now,
            maximumRetries: 0, cancellationToken: default), Is.True);

        var failure = await repository.GetTerminalFailureForInitialRequestAsync(original.Detail.ExternalCorrelationId, default);
        Assert.That(failure, Is.Not.Null);
        Assert.That(failure!.CorrelationId, Is.EqualTo(original.Detail.ExternalCorrelationId));
        Assert.That(failure.FailureReason, Is.EqualTo(reason[..200]));
    }

    private static Guid CorrelationId(LearnerEmploymentVerification verification) =>
        verification.LearnerEmploymentChecks.Single().Detail.CheckCorrelationId;

    private static Task<EmploymentCheckRequest?> Claim(EmploymentCheckRepository repository, LearnerEmploymentVerification verification) =>
        repository.TryClaimRetryAsync(verification.EmploymentVerificationId, CorrelationId(verification), Now, MaximumRetries, default);

    private EmploymentVerificationDbContext OpenContext() => new(options);

    private async Task<LearnerEmploymentVerification> LoadVerification(long id)
    {
        await using var database = OpenContext();
        return await database.LearnerEmploymentVerifications.AsNoTracking()
            .Include(verification => verification.Detail)
            .Include(verification => verification.LearnerEmploymentChecks).ThenInclude(check => check.Detail)
            .SingleAsync(verification => verification.EmploymentVerificationId == id);
    }

    private async Task<LearnerEmploymentVerification> InsertVerification(VerificationStatus status,
        DateTime? nextRetryTime = null, byte retryCount = 0, CheckStatus checkStatus = CheckStatus.Failed)
    {
        var check = new Check
        {
            CheckCorrelationId = Guid.NewGuid(),
            StartDate = new DateOnly(2026, 10, 1),
            EndDate = new DateOnly(2026, 10, 31),
            Reference = "Original check",
            RequestTime = Now.AddDays(-1),
            Status = (byte)checkStatus,
            FailureReason = checkStatus == CheckStatus.Failed ? "Original failure" : null
        };
        var verification = new LearnerEmploymentVerification
        {
            UniqueLearnerNumber = 1234567890,
            EmployerAccountId = 456,
            ApprenticeshipId = 789,
            Detail = new EmploymentVerification
            {
                ExternalCorrelationId = Guid.NewGuid(),
                Type = EmploymentVerificationType.NonEmployment,
                StartDate = check.StartDate,
                DurationInDays = 30,
                Status = status,
                RetryCount = retryCount,
                NextRetryTime = nextRetryTime,
                FailureReason = check.FailureReason
            },
            LearnerEmploymentChecks = [new LearnerEmploymentCheck
            {
                UniqueLearnerNumber = 1234567890,
                EmployerAccountId = 456,
                Detail = check
            }]
        };
        await using var database = OpenContext();
        await new EmploymentCheckRepository(database).SaveVerificationAsync(verification, default);
        return verification;
    }
}
