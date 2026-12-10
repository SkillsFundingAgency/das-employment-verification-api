using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using Reqnroll;
using SFA.DAS.EmploymentCheck.Types;
using SFA.DAS.EmploymentVerificationService.Messages.Learner.Events;
using SFA.DAS.EmploymentVerificationService.Models;
using Check = SFA.DAS.EmploymentVerificationService.Models.EmploymentCheck;
using EmploymentCheckStatus = SFA.DAS.EmploymentVerificationService.Models.EmploymentCheckStatus;

namespace SFA.DAS.EmploymentVerificationService.Specs.StepDefinitions;

[Binding]
public sealed class RetryEmploymentChecksSteps(TestSession scenario)
{
    private LearnerEmploymentVerification? beforeRetry;
    private DateTime retryStarted;
    private DateTime retryFinished;
    private string? failureReason;
    private Guid[] checkIdsBeforeRerun = [];
    private int registrationsBeforeRerun;

    [Given("the Employment Check API rejects the third registration with HTTP 503")]
    public void RejectFinalRegistration() => scenario.SetRegistrationResponses(200, 200, 503);

    [Given("an employment check has been registered for the verification")]
    public async Task RegisterInitialCheck()
    {
        Assert.That(scenario.RetryOptions.MaximumRetries, Is.EqualTo(2));
        Assert.That(scenario.RetryOptions.DelayDays, Is.EqualTo(30));
        await scenario.Publisher.PublishAsync(scenario.Command, CancellationToken.None);
        await AttemptIsRegistered(1);
    }

    [When("the Employment Check service reports a failed first attempt")]
    public Task FailFirstAttempt() => FailAttempt(1);

    [When("the Employment Check service reports a failed second attempt")]
    public Task FailSecondAttempt() => FailAttempt(2);

    [When("the Employment Check service reports a failed third attempt")]
    public Task FailThirdAttempt() => FailAttempt(3);

    private async Task FailAttempt(int attempt)
    {
        var verification = await scenario.VerificationQuery().SingleAsync();
        var check = Checks(verification).Last();
        Assert.That(verification.LearnerEmploymentChecks, Has.Count.EqualTo(attempt));
        Assert.That(check.Status, Is.EqualTo((byte)EmploymentCheckStatus.InProgress));
        scenario.CheckCorrelationId = check.CheckCorrelationId;
        failureReason = $"Employment Check failure on attempt {attempt}";
        await scenario.Publisher.PublishAsync(
            new EmploymentCheckCompletedEvent(check.CheckCorrelationId, null, DateTime.UtcNow, failureReason),
            CancellationToken.None);
        await AttemptIsFailed(attempt);
    }

    [Then("attempt {int} is marked Failed and the failure is recorded")]
    public async Task AttemptIsFailed(int attempt)
    {
        var verification = await scenario.WaitFor($"failed attempt {attempt}", token =>
            scenario.VerificationQuery().SingleOrDefaultAsync(row =>
                row.LearnerEmploymentChecks.Any(check =>
                    check.Detail.CheckCorrelationId == scenario.CheckCorrelationId &&
                    check.Detail.Status == (byte)EmploymentCheckStatus.Failed), token));
        var checks = Checks(verification);
        Assert.That(checks, Has.Length.EqualTo(attempt));
        Assert.Multiple(() =>
        {
            Assert.That(checks[^1].FailureReason, Is.EqualTo(failureReason));
            Assert.That(checks[^1].ResponseTime, Is.Not.Null);
            Assert.That(verification.Detail.FailureReason, Is.EqualTo(failureReason));
        });
    }

    [Then("the verification is AwaitingRetry with a retry scheduled after 30 days")]
    public async Task RetryIsScheduled() => AssertRetrySchedule(await scenario.VerificationQuery().SingleAsync());

    private void AssertRetrySchedule(LearnerEmploymentVerification verification)
    {
        var checks = Checks(verification);
        var failedCheck = checks[^1];
        Assert.That(failedCheck.ResponseTime, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(failedCheck.Status, Is.EqualTo((byte)EmploymentCheckStatus.Failed));
            Assert.That(verification.Detail.Status, Is.EqualTo(EmploymentVerificationStatus.AwaitingRetry));
            Assert.That(verification.Detail.RetryCount, Is.EqualTo(checks.Length - 1));
            Assert.That(verification.Detail.NextRetryTime,
                Is.EqualTo(failedCheck.ResponseTime!.Value.AddDays(scenario.RetryOptions.DelayDays)));
        });
    }

    [When("the scheduled retry becomes due and EVS processes it")]
    public async Task ProcessDueRetry()
    {
        beforeRetry = await scenario.VerificationQuery().SingleAsync();
        AssertRetrySchedule(beforeRetry);
        await scenario.MakeRetryDueAsync();
        retryStarted = DateTime.UtcNow;
        await scenario.RunRetryAsync();
        retryFinished = DateTime.UtcNow;
    }

    [Then("attempt {int} is registered")]
    public async Task AttemptIsRegistered(int attempt)
    {
        var verification = await scenario.WaitFor($"registered attempt {attempt}", token =>
            scenario.VerificationQuery().SingleOrDefaultAsync(row =>
                row.Detail.Status == EmploymentVerificationStatus.InProgress &&
                row.LearnerEmploymentChecks.Count == attempt, token));
        var checks = Checks(verification);
        var active = checks[^1];
        scenario.CheckCorrelationId = active.CheckCorrelationId;
        var posts = await scenario.WaitFor($"HTTP registration for attempt {attempt}", _ =>
        {
            var requests = scenario.RegistrationPosts();
            return Task.FromResult(requests.Count >= attempt ? requests : null);
        });
        Assert.Multiple(() =>
        {
            Assert.That(verification.Detail.RetryCount, Is.EqualTo(attempt - 1));
            Assert.That(verification.Detail.NextRetryTime, Is.Null);
            Assert.That(active.Status, Is.EqualTo((byte)EmploymentCheckStatus.InProgress));
            Assert.That(active.CheckCorrelationId, Is.Not.EqualTo(Guid.Empty));
            Assert.That(checks.Select(check => check.CheckCorrelationId), Is.Unique);
            Assert.That(posts.Select(post => post.CheckCorrelationId),
                Is.EqualTo(checks.Select(check => check.CheckCorrelationId)));
            Assert.That(posts[^1].StatusCode, Is.EqualTo(200));
        });
    }

    [Then("the retry keeps the original verification and business request details")]
    public async Task RetryKeepsOriginalDetails()
    {
        var verification = await scenario.VerificationQuery().SingleAsync();
        var original = beforeRetry!;
        var previousCheck = Checks(original).Single();
        var retry = Checks(verification)[^1];
        var posts = scenario.RegistrationPosts();
        var initialBody = posts[0].Body;
        var retryBody = posts[1].Body;
        Assert.Multiple(() =>
        {
            Assert.That(verification.Detail.Id, Is.EqualTo(original.Detail.Id));
            Assert.That(verification.Detail.ExternalCorrelationId, Is.EqualTo(scenario.Command.CorrelationId));
            Assert.That(verification.Detail.RetryCount, Is.EqualTo(original.Detail.RetryCount + 1));
            Assert.That(verification.Detail.Reference, Is.EqualTo(scenario.Command.Reference));
            Assert.That(retry.Reference, Is.EqualTo(previousCheck.Reference));
            Assert.That(retry.StartDate, Is.EqualTo(previousCheck.StartDate));
            Assert.That(retry.EndDate, Is.EqualTo(previousCheck.EndDate));
            Assert.That(initialBody.GetProperty("uln").GetInt64(), Is.EqualTo(scenario.Command.ULN));
            Assert.That(initialBody.GetProperty("apprenticeshipAccountId").GetInt64(),
                Is.EqualTo(scenario.Command.EmployerAccountIdentifier));
            Assert.That(initialBody.GetProperty("apprenticeshipId").GetInt64(), Is.EqualTo(scenario.Command.ApprenticeshipId));
            Assert.That(initialBody.GetProperty("checkType").GetString(), Is.EqualTo("VerifyNotEmployed"));
            Assert.That(initialBody.GetProperty("minDate").GetDateTime(), Is.EqualTo(scenario.Command.StartDate));
            Assert.That(initialBody.GetProperty("maxDate").GetDateTime(),
                Is.EqualTo(scenario.Command.StartDate.AddDays(scenario.Command.DurationInDays)));
            foreach (var property in initialBody.EnumerateObject().Where(property => property.Name != "correlationId"))
            {
                Assert.That(retryBody.GetProperty(property.Name).GetRawText(),
                    Is.EqualTo(property.Value.GetRawText()), property.Name);
            }
        });
    }

    [Then("the new check records when the retry was initiated")]
    public async Task RetryInitiationIsRecorded()
    {
        var verification = await scenario.VerificationQuery().SingleAsync();
        Assert.That(Checks(verification)[^1].RequestTime, Is.InRange(retryStarted, retryFinished));
    }

    [When("EVS processes retries again")]
    public async Task RerunRetries()
    {
        var verification = await scenario.VerificationQuery().SingleAsync();
        checkIdsBeforeRerun = Checks(verification).Select(check => check.CheckCorrelationId).ToArray();
        registrationsBeforeRerun = scenario.RegistrationPosts().Count;
        await scenario.RunRetryAsync(expectDueVerification: false);
    }

    [Then("no additional check or registration is created")]
    public async Task NoAdditionalAttempt()
    {
        var verification = await scenario.VerificationQuery().SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(Checks(verification).Select(check => check.CheckCorrelationId), Is.EqualTo(checkIdsBeforeRerun));
            Assert.That(verification.Detail.RetryCount, Is.EqualTo(checkIdsBeforeRerun.Length - 1));
            Assert.That(scenario.RegistrationPosts(), Has.Count.EqualTo(registrationsBeforeRerun));
        });
    }

    [Then("the verification is Failed with three failed checks and no further retry")]
    public async Task VerificationHasFailed()
    {
        var verification = await scenario.VerificationQuery().SingleAsync();
        var checks = Checks(verification);
        Assert.That(checks, Has.Length.EqualTo(3));
        Assert.Multiple(() =>
        {
            Assert.That(checks.Select(check => check.Status), Is.All.EqualTo((byte)EmploymentCheckStatus.Failed));
            Assert.That(verification.Detail.RetryCount, Is.EqualTo(2));
            Assert.That(verification.Detail.Status, Is.EqualTo(EmploymentVerificationStatus.Failed));
            Assert.That(verification.Detail.NextRetryTime, Is.Null);
            Assert.That(verification.Detail.FailureReason, Is.Not.Null.And.Not.Empty);
            Assert.That(verification.Detail.FailureReason, Is.EqualTo(checks[^1].FailureReason));
        });
    }

    [Then("the third check records the HTTP 503 registration failure")]
    public async Task FinalRegistrationFailureIsRecorded()
    {
        var verification = await scenario.VerificationQuery().SingleAsync();
        var finalCheck = Checks(verification)[^1];
        var posts = scenario.RegistrationPosts();
        Assert.Multiple(() =>
        {
            Assert.That(posts.Select(post => post.StatusCode), Is.EqualTo(new[] { 200, 200, 503 }));
            Assert.That(posts[^1].CheckCorrelationId, Is.EqualTo(finalCheck.CheckCorrelationId));
            Assert.That(finalCheck.FailureReason, Does.Contain("503"));
        });
    }

    [Then("a VerifyNotEmployedFailed event contains the original correlation ID and persisted failure reason")]
    public async Task TerminalFailureIsPublished()
    {
        var verification = await scenario.VerificationQuery().SingleAsync();
        var message = await scenario.WaitFor("VerifyNotEmployedFailed", scenario.FindFailure);
        var failure = message.Body.ToObjectFromJson<VerifyNotEmployedFailed>();
        Assert.That(failure, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(failure!.CorrelationId, Is.EqualTo(scenario.Command.CorrelationId));
            Assert.That(failure.FailureReason, Is.EqualTo(verification.Detail.FailureReason));
        });
    }

    [Then("no terminal failure event is published while retries remain")]
    public Task NoPrematureFailure() => AssertNoOutcome("VerifyNotEmployedFailed", scenario.FindFailure);

    [Then("no VerifyNotEmployedCompleted event is published")]
    public Task NoCompletion() => AssertNoOutcome("VerifyNotEmployedCompleted", scenario.FindCompletion);

    private static async Task AssertNoOutcome(string eventName,
        Func<CancellationToken, Task<Azure.Messaging.ServiceBus.ServiceBusReceivedMessage?>> findOutcome)
    {
        var observationTime = TimeSpan.FromSeconds(5);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            Assert.That(await findOutcome(timeout.Token), Is.Null, $"Unexpected {eventName} event.");
            await Task.Delay(TimeSpan.FromMilliseconds(500), timeout.Token);
        }
        while (elapsed.Elapsed < observationTime);
    }

    private static Check[] Checks(LearnerEmploymentVerification verification) =>
        verification.LearnerEmploymentChecks.OrderBy(check => check.Id).Select(check => check.Detail).ToArray();
}
