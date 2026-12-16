using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using Reqnroll;
using SFA.DAS.EmploymentCheck.Types;
using SFA.DAS.EmploymentVerificationService.Messages.Learner.Commands;
using SFA.DAS.EmploymentVerificationService.Messages.Learner.Events;
using SFA.DAS.EmploymentVerificationService.Models;
using EmploymentCheckStatus = SFA.DAS.EmploymentVerificationService.Models.EmploymentCheckStatus;

namespace SFA.DAS.EmploymentVerificationService.Specs.StepDefinitions;

[Binding]
public sealed class VerifyNotEmployedSteps(TestSession scenario)
{
    private bool requestWasNew;
    private EmploymentCheckCompletedEvent? completion;
    private VerifyNotEmployedCompleted? receivedCompletion;
    private Action? assertRequestStatus;

    [BeforeScenario("VerifyEmployed")]
    public void UseVerifyEmployed() => scenario.UseVerifyEmployed();

    [Given("a VerifyEmployed check has been published by a consuming service")]
    [Given("a VerifyNotEmployed check has been published by a consuming service")]
    public async Task PublishedRequest()
    {
        requestWasNew = !await scenario.DataContext.LearnerEmploymentVerifications
            .AnyAsync(verification => verification.Detail.ExternalCorrelationId == scenario.Command.CorrelationId);
        Assert.That(requestWasNew, Is.True);
    }

    [When("EVS receives the request")]
    public async Task ReceiveRequest()
    {
        await PublishCommandAndWaitForRegistration();
    }

    [When("the same request has not been received previously")]
    public async Task RequestWasNotReceivedPreviously()
    {
        Assert.That(requestWasNew, Is.True);
        Assert.That(await scenario.DataContext.LearnerEmploymentVerifications
            .CountAsync(verification => verification.Detail.ExternalCorrelationId == scenario.Command.CorrelationId), Is.EqualTo(1));
    }

    [Given("the employment check result has been received from the Employment Check service")]
    public async Task ReceiveEmploymentCheckResult()
    {
        var checkCorrelationId = await PublishCommandAndWaitForRegistration();
        completion = new EmploymentCheckCompletedEvent(checkCorrelationId, false, DateTime.UtcNow, "");
    }

    [Given(@"^the employment check request has completed successfully \(no errors or exceptions\)$")]
    public void SuccessfulEmploymentCheck()
    {
        Assert.That(completion, Is.Not.Null);
        Assert.That(completion!.ErrorType, Is.Null.Or.Empty);
        Assert.That(completion.EmploymentResult.HasValue, Is.True);
    }

    [Given(@"^the result returns an employed = ‘false’ result \(failure response\)$")]
    [Given(@"^the result returns an employed = 'false' result \(success response\)$")]
    public void LearnerIsNotEmployed() => SetEmploymentResult(false);

    [Given(@"^the result returns an employed = ‘true’ result \(success response\)$")]
    [Given(@"^the result returns employed = 'true' result \(failure response\)$")]
    public void LearnerIsEmployed() => SetEmploymentResult(true);

    private void SetEmploymentResult(bool employed)
    {
        Assert.That(completion, Is.Not.Null);
        completion = new EmploymentCheckCompletedEvent(completion!.CorrelationId, employed, completion.CheckDate, completion.ErrorType);
    }

    private async Task<Guid> PublishCommandAndWaitForRegistration()
    {
        // The publisher uses the generic argument for the enclosed message type.
        await (scenario.Command switch
        {
            VerifyEmployed command => scenario.Publisher.PublishAsync(command, CancellationToken.None),
            VerifyNotEmployed command => scenario.Publisher.PublishAsync(command, CancellationToken.None),
            _ => throw new InvalidOperationException("Unsupported verification command.")
        });
        var verification = await WaitForVerification("the verification and initial check in SQL",
            value => value.LearnerEmploymentChecks.Count == 1);
        scenario.CheckCorrelationId = verification.LearnerEmploymentChecks.Single().Detail.CheckCorrelationId;
        await scenario.WaitFor("a RegisterCheck response from WireMock", _ =>
            Task.FromResult(scenario.Api.LogEntries.FirstOrDefault(entry => entry.ResponseMessage is not null &&
                IsScenarioRegistration(entry.RequestMessage?.Body))));
        using var request = ReadSubmittedRequest();
        return request.RootElement.GetProperty("correlationId").GetGuid();
    }

    [When("the result is processed")]
    public async Task ProcessResult()
    {
        Assert.That(completion, Is.Not.Null);
        await scenario.Publisher.PublishAsync(completion!, CancellationToken.None);
    }

    [When("the result is matched to the verify request")]
    public async Task ResultMatchesRequest()
    {
        Assert.That(completion, Is.Not.Null);
        var verification = await LoadVerificationAsync();
        Assert.That(completion!.CorrelationId, Is.EqualTo(verification.LearnerEmploymentChecks.Single().Detail.CheckCorrelationId));
        Assert.That(completion.CorrelationId, Is.Not.EqualTo(verification.Detail.ExternalCorrelationId));
    }

    [Then("the request details are stored in EVS with Request Status ‘In Progress’ and NumberOfAttempts '1'")]
    [Then("the request details are stored in the EVS EmploymentVerification and EmploymentCheck tables with Status 'InProgress' and one initial check")]
    public async Task RequestIsInProgress()
    {
        var verification = await LoadVerificationAsync();
        Assert.That(verification.LearnerEmploymentChecks, Has.Count.EqualTo(1), "NumberOfAttempts");
        var check = verification.LearnerEmploymentChecks.Single().Detail;
        Assert.Multiple(() =>
        {
            Assert.That(verification.Detail.Type, Is.EqualTo(scenario.Command is VerifyEmployed
                ? EmploymentVerificationType.Employment : EmploymentVerificationType.NonEmployment));
            Assert.That(verification.UniqueLearnerNumber, Is.EqualTo(scenario.Command.ULN));
            Assert.That(verification.EmployerAccountId, Is.EqualTo(scenario.Command.EmployerAccountIdentifier));
            Assert.That(verification.ApprenticeshipId, Is.EqualTo(scenario.Command.ApprenticeshipId));
            Assert.That(verification.Detail.Reference, Is.EqualTo(scenario.Command.Reference));
            Assert.That(verification.Detail.StartDate, Is.EqualTo(DateOnly.FromDateTime(scenario.Command.StartDate)));
            Assert.That(verification.Detail.DurationInDays, Is.EqualTo(scenario.Command.DurationInDays));
            Assert.That(verification.Detail.RetryCount, Is.Zero);
            Assert.That(verification.Detail.Status, Is.EqualTo(EmploymentVerificationStatus.InProgress));
            Assert.That(check.StartDate, Is.EqualTo(verification.Detail.StartDate));
            Assert.That(check.EndDate, Is.EqualTo(verification.Detail.StartDate.AddDays(verification.Detail.DurationInDays)));
            Assert.That(check.Status, Is.EqualTo((byte)EmploymentCheckStatus.InProgress));
        });
    }

    private IQueryable<LearnerEmploymentVerification> VerificationQuery() =>
        scenario.DataContext.LearnerEmploymentVerifications.AsNoTracking()
            .Include(verification => verification.Detail)
            .Include(verification => verification.LearnerEmploymentChecks).ThenInclude(check => check.Detail)
            .Where(verification => verification.Detail.ExternalCorrelationId == scenario.Command.CorrelationId);

    private Task<LearnerEmploymentVerification> LoadVerificationAsync() => VerificationQuery().SingleAsync();

    private Task<LearnerEmploymentVerification> WaitForVerification(
        string expected, Func<LearnerEmploymentVerification, bool> matches) =>
        scenario.WaitFor(expected, async cancellationToken =>
        {
            var verification = await VerificationQuery().SingleOrDefaultAsync(cancellationToken);
            return verification is not null && matches(verification) ? verification : null;
        });

    [Then("EVS constructs the outgoing RegisterEmploymentCheck request to the Employment Check service")]
    [Then("EVS constructs the outgoing RegisterCheckRequest to the Employment Check service")]
    public async Task RegisterCheckRequestWasConstructed()
    {
        var request = scenario.Api.LogEntries.Single(entry => IsScenarioRegistration(entry.RequestMessage?.Body)).RequestMessage!;
        Assert.That(request.Path, Is.EqualTo("/api/EmploymentCheck/RegisterCheck"));
        Assert.That(request.Method, Is.EqualTo("POST"));
        using var json = ReadSubmittedRequest();
        var body = json.RootElement;
        var verification = await LoadVerificationAsync();
        var check = verification.LearnerEmploymentChecks.Single().Detail;
        Assert.Multiple(() =>
        {
            Assert.That(body.EnumerateObject().Select(property => property.Name), Is.EquivalentTo(new[]
                { "correlationId", "checkType", "uln", "apprenticeshipAccountId", "apprenticeshipId", "minDate", "maxDate" }));
            Assert.That(body.GetProperty("correlationId").GetGuid(), Is.EqualTo(check.CheckCorrelationId)
                .And.Not.EqualTo(scenario.Command.CorrelationId));
            Assert.That(body.GetProperty("checkType").GetString(), Is.EqualTo(scenario.Command.GetType().Name));
            Assert.That(body.GetProperty("uln").GetInt64(), Is.EqualTo(scenario.Command.ULN));
            Assert.That(body.GetProperty("apprenticeshipAccountId").GetInt32(), Is.EqualTo(scenario.Command.EmployerAccountIdentifier));
            Assert.That(body.GetProperty("apprenticeshipId").GetInt64(), Is.EqualTo(scenario.Command.ApprenticeshipId));
            Assert.That(body.GetProperty("minDate").GetDateTime(), Is.EqualTo(scenario.Command.StartDate));
            Assert.That(body.GetProperty("maxDate").GetDateTime(), Is.EqualTo(scenario.Command.StartDate.AddDays(30)));
        });
    }

    private JsonDocument ReadSubmittedRequest() =>
        JsonDocument.Parse(scenario.Api.LogEntries.Single(entry => IsScenarioRegistration(entry.RequestMessage?.Body)).RequestMessage!.Body!);

    private bool IsScenarioRegistration(string? body)
    {
        if (body is null)
        {
            return false;
        }

        using var request = JsonDocument.Parse(body);
        return request.RootElement.TryGetProperty("correlationId", out var id) &&
            id.TryGetGuid(out var correlationId) && correlationId == scenario.CheckCorrelationId;
    }

    [Then("the request is submitted")]
    public void RequestWasSubmitted()
    {
        var registration = scenario.Api.LogEntries.Single(entry => IsScenarioRegistration(entry.RequestMessage?.Body));
        Assert.That(registration.ResponseMessage!.StatusCode, Is.EqualTo(200));
    }

    [Then("^the status value stored in the EVS EmploymentVerification table is updated to '(Employed|NotEmployed)'$")]
    public async Task VerificationStatusWasUpdated(EmploymentVerificationStatus verificationStatus)
    {
        var verification = await WaitForVerification($"SQL verification status {verificationStatus}",
            value => value.Detail.Status == verificationStatus);
        Assert.That(verification.Detail.Status, Is.EqualTo(verificationStatus));
    }

    [Then("^the result is stored in the EmploymentCheck table with status '(Employed|NotEmployed)'$")]
    public async Task CheckResultWasSaved(EmploymentCheckStatus checkStatus)
    {
        var verification = await WaitForVerification($"SQL check status {checkStatus} and response time",
            value => value.LearnerEmploymentChecks.Single().Detail is { } detail &&
                detail.Status == (byte)checkStatus && detail.ResponseTime is not null);
        var check = verification.LearnerEmploymentChecks.Single().Detail;
        Assert.Multiple(() =>
        {
            Assert.That(check.Status, Is.EqualTo((byte)checkStatus));
            Assert.That(check.ResponseTime, Is.Not.Null);
        });
    }

    private Task<LearnerEmploymentVerification> WaitForResponse() =>
        WaitForVerification("the matched employment check response",
            value => value.LearnerEmploymentChecks.Single().Detail.ResponseTime is not null);

    // Keep the ticket's literal status expectations and check them alongside the event
    // so a status mismatch does not prevent observation of the published message.
    [Then("the status value stored in EVS for the employment verification request is updated to ‘Completed’")]
    public async Task VerificationWasCompleted()
    {
        var status = (await WaitForResponse()).Detail.Status;
        assertRequestStatus = () => Assert.That(status.ToString(), Is.EqualTo("Completed"), "Verification status");
    }

    [Then("an Employed status is stored in EVS for the employment check request")]
    public async Task CheckWasEmployed()
    {
        var check = (await WaitForResponse()).LearnerEmploymentChecks.Single().Detail;
        assertRequestStatus = () => Assert.That((EmploymentCheckStatus)check.Status,
            Is.EqualTo(EmploymentCheckStatus.Employed), "Check request status");
    }

    [Then("the result is stored in EVS for the employment verification response with Employed=True")]
    public async Task VerificationResultWasEmployed()
    {
        var verification = await WaitForResponse();
        Assert.That(verification.Detail.Status, Is.EqualTo(EmploymentVerificationStatus.Employed));
    }

    [Then("the result is stored in EVS for the employment check response with Employed=False")]
    public async Task CheckResultWasNotEmployed()
    {
        var check = (await WaitForResponse()).LearnerEmploymentChecks.Single().Detail;
        Assert.That((EmploymentCheckStatus)check.Status, Is.EqualTo(EmploymentCheckStatus.NotEmployed));
    }

    [Then("^EVS publishes the VerifyEmploymentCompleted message with Employed=(True|False)$")]
    public async Task EmploymentCompletionWasPublished(bool employed)
    {
        var sent = await scenario.WaitFor("VerifyEmploymentCompleted on the test subscription",
            scenario.FindCompletion<VerifyEmploymentCompleted>);
        var message = sent.Body.ToObjectFromJson<VerifyEmploymentCompleted>()!;
        Assert.Multiple(() =>
        {
            Assert.That(assertRequestStatus, Is.Not.Null);
            assertRequestStatus?.Invoke();
            Assert.That(message.CorrelationId, Is.EqualTo(scenario.Command.CorrelationId));
            Assert.That(message.ULN, Is.EqualTo(scenario.Command.ULN));
            Assert.That(message.EmployerAccountIdentifier, Is.EqualTo(scenario.Command.EmployerAccountIdentifier));
            Assert.That(message.ApprenticeshipId, Is.EqualTo(scenario.Command.ApprenticeshipId));
            Assert.That(message.Employed, Is.EqualTo(employed));
        });
    }

    [Then("^EVS publishes a VerifyNotEmployedCompleted message with NotEmployed=(True|False)$")]
    public async Task CompletionWasPublished(bool notEmployed)
    {
        var sent = await scenario.WaitFor("VerifyNotEmployedCompleted on the test subscription",
            scenario.FindCompletion<VerifyNotEmployedCompleted>);
        var message = sent.Body.ToObjectFromJson<VerifyNotEmployedCompleted>()!;
        receivedCompletion = message;
        Assert.Multiple(() =>
        {
            Assert.That(sent.Subject, Is.Null);
            Assert.That(sent.CorrelationId, Is.Null);
            Assert.That(message.CorrelationId, Is.EqualTo(scenario.Command.CorrelationId));
            Assert.That(message.ULN, Is.EqualTo(scenario.Command.ULN));
            Assert.That(message.EmployerAccountIdentifier, Is.EqualTo(scenario.Command.EmployerAccountIdentifier));
            Assert.That(message.ApprenticeshipId, Is.EqualTo(scenario.Command.ApprenticeshipId));
            Assert.That(message.NotEmployed, Is.EqualTo(notEmployed));
        });
    }

    [Then("processing ends")]
    public void ProcessingHasEnded()
    {
        Assert.Multiple(() =>
        {
            Assert.That(receivedCompletion?.CorrelationId, Is.EqualTo(scenario.Command.CorrelationId));
            Assert.That(scenario.Api.LogEntries.Count(entry => IsScenarioRegistration(entry.RequestMessage?.Body)), Is.EqualTo(1));
        });
    }
}
