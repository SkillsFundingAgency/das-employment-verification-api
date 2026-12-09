using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using SFA.DAS.EmploymentVerificationService.Application.Models;
using SFA.DAS.EmploymentVerificationService.Application.Persistence;
using SFA.DAS.EmploymentVerificationService.Application.Services;
using SFA.DAS.EmploymentVerificationService.Messages.Learner.Events;

namespace SFA.DAS.EmploymentVerificationService.Application.UnitTests.Services;

[TestFixture]
public class RetryEmploymentChecksServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
    private const byte MaximumRetries = 4;
    private const int DelayDays = 4;
    private const int BatchSize = 10;
    private const string FailureReason = "Registration failed (Unknown)";

    private Mock<IEmploymentCheckRepository> repository = null!;
    private Mock<IEmploymentCheckClient> client = null!;
    private Mock<IMessagePublisher> publisher = null!;
    private Mock<TimeProvider> clock = null!;
    private RetryEmploymentChecksService service = null!;

    [SetUp]
    public void SetUp()
    {
        repository = new Mock<IEmploymentCheckRepository>(MockBehavior.Strict);
        client = new Mock<IEmploymentCheckClient>(MockBehavior.Strict);
        publisher = new Mock<IMessagePublisher>(MockBehavior.Strict);
        clock = new Mock<TimeProvider>();
        clock.Setup(x => x.GetUtcNow()).Returns(Now);
        service = new RetryEmploymentChecksService(repository.Object, client.Object, publisher.Object,
            new EmploymentCheckRetryOptions(MaximumRetries, DelayDays), clock.Object,
            NullLogger<RetryEmploymentChecksService>.Instance);
    }

    [Test]
    public void RetryOptions_DefaultToTwoRetriesAndThirtyDays()
    {
        Assert.Multiple(() =>
        {
            Assert.That(EmploymentCheckRetryOptions.DefaultMaximumRetries, Is.EqualTo(2));
            Assert.That(EmploymentCheckRetryOptions.DefaultDelayDays, Is.EqualTo(30));
        });
    }

    [Test]
    public async Task ProcessAsync_WithNoDueRetries_DoesNotSubmit()
    {
        ArrangeDue([]);

        await service.ProcessAsync(BatchSize, default);

        repository.VerifyAll();
        repository.VerifyNoOtherCalls();
        client.VerifyNoOtherCalls();
    }

    [Test]
    public async Task ProcessAsync_SubmitsAndAcceptsTheRequestReturnedByTheClaim()
    {
        var candidate = CreateCandidate(1);
        var request = CreateClaimedRequest(candidate);
        ArrangeDue([candidate]);
        ArrangeClaim(candidate, request);
        client.Setup(x => x.SendAsync(It.Is<EmploymentCheckRequest>(sent => ReferenceEquals(sent, request)), default))
            .Returns(Task.CompletedTask);
        repository.Setup(x => x.TryRecordRegistrationAcceptedAsync(request.CorrelationId, default)).ReturnsAsync(true);

        await service.ProcessAsync(BatchSize, default);

        repository.VerifyAll();
        repository.VerifyNoOtherCalls();
        client.Verify(x => x.SendAsync(request, default), Times.Once);
    }

    [Test]
    public async Task ProcessAsync_WhenClaimIsUnsuccessful_DoesNotSubmitAgain()
    {
        var candidate = CreateCandidate(1);
        ArrangeDue([candidate]);
        ArrangeClaim(candidate, null);

        await service.ProcessAsync(BatchSize, default);

        repository.VerifyAll();
        repository.VerifyNoOtherCalls();
        client.VerifyNoOtherCalls();
    }

    [TestCase(0)]
    [TestCase(MaximumRetries - 1)]
    public async Task ProcessAsync_PassesFailureTimeDelayAndRetryBudgetToRepository(int previousRetryCount)
    {
        var candidate = CreateCandidate(1) with { RetryCount = (byte)previousRetryCount };
        var request = CreateClaimedRequest(candidate);
        var failureTime = Now.AddMinutes(2);
        clock.SetupSequence(x => x.GetUtcNow()).Returns(Now).Returns(Now).Returns(failureTime);
        ArrangeDue([candidate]);
        ArrangeClaim(candidate, request);
        client.Setup(x => x.SendAsync(request, default)).ThrowsAsync(new HttpRequestException(new string('x', 500)));
        repository.Setup(x => x.TryRecordCheckFailureAsync(request.CorrelationId, FailureReason, failureTime.UtcDateTime,
            failureTime.AddDays(DelayDays).UtcDateTime, MaximumRetries, default)).ReturnsAsync(true);
        VerifyNotEmployedFailed? failure = null;
        if (previousRetryCount == MaximumRetries - 1)
        {
            failure = new VerifyNotEmployedFailed { CorrelationId = candidate.ExternalCorrelationId, FailureReason = FailureReason };
            publisher.Setup(x => x.PublishAsync(failure, default, true)).Returns(Task.CompletedTask);
        }
        repository.Setup(x => x.GetTerminalFailureForCheckAsync(request.CorrelationId, default)).ReturnsAsync(failure);

        await service.ProcessAsync(BatchSize, default);

        publisher.VerifyAll();
        repository.VerifyAll();
        repository.VerifyNoOtherCalls();
        client.Verify(x => x.SendAsync(request, default), Times.Once);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ProcessAsync_ProcessesTheNextCandidateAfterPersistingTheFirstOutcome(bool firstRequestFails)
    {
        var first = CreateCandidate(1);
        var second = CreateCandidate(2);
        var firstRequest = CreateClaimedRequest(first);
        var secondRequest = CreateClaimedRequest(second);
        var firstOutcome = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ArrangeDue([first, second]);
        ArrangeClaim(first, firstRequest);
        ArrangeClaim(second, secondRequest);
        if (firstRequestFails)
        {
            client.Setup(x => x.SendAsync(firstRequest, default)).ThrowsAsync(new HttpRequestException());
            ArrangeFailure(firstRequest).Returns(firstOutcome.Task);
            repository.Setup(x => x.GetTerminalFailureForCheckAsync(firstRequest.CorrelationId, default))
                .ReturnsAsync((VerifyNotEmployedFailed?)null);
        }
        else
        {
            client.Setup(x => x.SendAsync(firstRequest, default)).Returns(Task.CompletedTask);
            repository.Setup(x => x.TryRecordRegistrationAcceptedAsync(firstRequest.CorrelationId, default))
                .Returns(firstOutcome.Task);
        }
        client.Setup(x => x.SendAsync(secondRequest, default)).Returns(Task.CompletedTask);
        repository.Setup(x => x.TryRecordRegistrationAcceptedAsync(secondRequest.CorrelationId, default)).ReturnsAsync(true);

        var processing = service.ProcessAsync(BatchSize, default);
        repository.Verify(x => x.TryClaimRetryAsync(second.VerificationId, second.FailedCheckCorrelationId,
            Now.UtcDateTime, MaximumRetries, default), Times.Never);
        firstOutcome.SetResult(true);
        await processing;

        repository.VerifyAll();
        client.Verify(x => x.SendAsync(firstRequest, default), Times.Once);
        client.Verify(x => x.SendAsync(secondRequest, default), Times.Once);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ProcessAsync_PropagatesOutcomePersistenceErrors(bool apiFailed)
    {
        var candidate = CreateCandidate(1);
        var request = CreateClaimedRequest(candidate);
        var error = new InvalidOperationException("SQL update failed");
        ArrangeDue([candidate]);
        ArrangeClaim(candidate, request);
        if (apiFailed)
        {
            client.Setup(x => x.SendAsync(request, default)).ThrowsAsync(new HttpRequestException());
            ArrangeFailure(request).ThrowsAsync(error);
        }
        else
        {
            client.Setup(x => x.SendAsync(request, default)).Returns(Task.CompletedTask);
            repository.Setup(x => x.TryRecordRegistrationAcceptedAsync(request.CorrelationId, default)).ThrowsAsync(error);
        }

        Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => service.ProcessAsync(BatchSize, default)),
            Is.SameAs(error));
    }

    [Test]
    public void ProcessAsync_WhenFailureWasNotRecorded_ReportsTheUnappliedOutcome()
    {
        var candidate = CreateCandidate(1);
        var request = CreateClaimedRequest(candidate);
        var failure = new HttpRequestException();
        ArrangeDue([candidate]);
        ArrangeClaim(candidate, request);
        client.Setup(x => x.SendAsync(request, default)).ThrowsAsync(failure);
        ArrangeFailure(request).ReturnsAsync(false);

        var error = Assert.ThrowsAsync<InvalidOperationException>(() => service.ProcessAsync(BatchSize, default));
        Assert.That(error!.Message, Does.Contain(request.CorrelationId.ToString()));
        Assert.That(error.InnerException, Is.SameAs(failure));
    }

    [Test]
    public void ProcessAsync_WhenCallerCancelsDuringSend_PropagatesCancellationWithoutRecordingFailure()
    {
        using var source = new CancellationTokenSource();
        var candidate = CreateCandidate(1);
        var request = CreateClaimedRequest(candidate);
        ArrangeDue([candidate], source.Token);
        ArrangeClaim(candidate, request, source.Token);
        client.Setup(x => x.SendAsync(request, source.Token)).Returns(() =>
        {
            source.Cancel();
            return Task.FromCanceled(source.Token);
        });

        var error = Assert.CatchAsync<OperationCanceledException>(() => service.ProcessAsync(BatchSize, source.Token));
        Assert.That(error!.CancellationToken, Is.EqualTo(source.Token));
        repository.VerifyAll();
        repository.VerifyNoOtherCalls();
    }

    [Test]
    public void ProcessAsync_WhenAlreadyCancelled_DoesNotQueryForRetries()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();

        Assert.ThrowsAsync<OperationCanceledException>(() => service.ProcessAsync(BatchSize, source.Token));
        repository.VerifyNoOtherCalls();
        client.VerifyNoOtherCalls();
    }

    private void ArrangeDue(IReadOnlyList<EmploymentCheckRetryCandidate> candidates, CancellationToken token = default) =>
        repository.Setup(x => x.GetDueRetriesAsync(Now.UtcDateTime, MaximumRetries, BatchSize, token)).ReturnsAsync(candidates);

    private void ArrangeClaim(EmploymentCheckRetryCandidate candidate, EmploymentCheckRequest? request, CancellationToken token = default) =>
        repository.Setup(x => x.TryClaimRetryAsync(candidate.VerificationId, candidate.FailedCheckCorrelationId,
            Now.UtcDateTime, MaximumRetries, token)).ReturnsAsync(request);

    private Moq.Language.Flow.ISetup<IEmploymentCheckRepository, Task<bool>> ArrangeFailure(EmploymentCheckRequest request) =>
        repository.Setup(x => x.TryRecordCheckFailureAsync(request.CorrelationId, FailureReason, Now.UtcDateTime,
            Now.AddDays(DelayDays).UtcDateTime, MaximumRetries, default));

    private static EmploymentCheckRetryCandidate CreateCandidate(long id) =>
        new(id, Guid.NewGuid(), Guid.NewGuid(), 1234567890, 456, 789,
            new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31), "reference", 0);

    private static EmploymentCheckRequest CreateClaimedRequest(EmploymentCheckRetryCandidate candidate) =>
        new(Guid.NewGuid(), candidate.UniqueLearnerNumber, candidate.EmployerAccountId, candidate.ApprenticeshipId,
            candidate.Reference, candidate.StartDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            candidate.EndDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), candidate.RetryCount + 1,
            (byte)EmploymentCheckStatus.InProgress, Now.UtcDateTime);
}
