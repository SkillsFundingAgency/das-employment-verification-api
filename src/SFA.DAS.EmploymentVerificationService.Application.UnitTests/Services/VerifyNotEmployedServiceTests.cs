using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using SFA.DAS.EmploymentVerificationService.Application.Mapping;
using SFA.DAS.EmploymentVerificationService.Application.Models;
using SFA.DAS.EmploymentVerificationService.Application.Persistence;
using SFA.DAS.EmploymentVerificationService.Application.Services;
using SFA.DAS.EmploymentVerificationService.Messages.Learner.Commands;
using SFA.DAS.EmploymentVerificationService.Messages.Learner.Events;
using SFA.DAS.EmploymentVerificationService.Models;
using CheckStatus = SFA.DAS.EmploymentVerificationService.Application.Models.EmploymentCheckStatus;

namespace SFA.DAS.EmploymentVerificationService.Application.UnitTests.Services;

[TestFixture]
public class VerifyNotEmployedServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 29, 12, 0, 0, TimeSpan.Zero);
    private const int DelayDays = 4;
    private const byte MaximumRetries = 2;
    private Mock<IEmploymentCheckRepository> repository = null!;
    private Mock<IEmploymentCheckClient> client = null!;
    private Mock<IMessagePublisher> publisher = null!;
    private EmploymentCheckRequestFactory factory = null!;
    private VerifyNotEmployedService service = null!;
    private VerifyNotEmployed command = null!;

    [SetUp]
    public void SetUp()
    {
        repository = new Mock<IEmploymentCheckRepository>(MockBehavior.Strict);
        client = new Mock<IEmploymentCheckClient>(MockBehavior.Strict);
        publisher = new Mock<IMessagePublisher>(MockBehavior.Strict);
        var clock = new Mock<TimeProvider>();
        clock.Setup(x => x.GetUtcNow()).Returns(Now);
        factory = new EmploymentCheckRequestFactory(clock.Object);
        service = new VerifyNotEmployedService(repository.Object, factory, client.Object, publisher.Object,
            new EmploymentCheckRetryOptions(MaximumRetries, DelayDays),
            clock.Object, NullLogger<VerifyNotEmployedService>.Instance);
        command = new VerifyNotEmployed
        {
            CorrelationId = Guid.NewGuid(),
            ULN = 1234567890,
            EmployerAccountIdentifier = 456,
            ApprenticeshipId = 789,
            Reference = "reference",
            StartDate = new DateTime(2026, 1, 1),
            DurationInDays = 30
        };
    }

    [TestCase(0, 30)]
    [TestCase(15, 15)]
    public async Task ProcessAsync_SavesVerificationAndCheckBeforeSending(int duration, int expectedDuration)
    {
        // Arrange
        command.DurationInDays = duration;
        LearnerEmploymentVerification? saved = null;
        EmploymentCheckRequest? sent = null;
        var saveCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        repository.Setup(x => x.VerificationExists(command.CorrelationId, CancellationToken.None)).ReturnsAsync(false);
        repository.Setup(x => x.SaveVerificationAsync(It.IsAny<LearnerEmploymentVerification>(), CancellationToken.None))
            .Callback<LearnerEmploymentVerification, CancellationToken>((verification, _) => saved = verification)
            .Returns(saveCompleted.Task);
        client.Setup(x => x.SendAsync(It.IsAny<EmploymentCheckRequest>(), CancellationToken.None))
            .Callback<EmploymentCheckRequest, CancellationToken>((request, _) => sent = request)
            .Returns(Task.CompletedTask);

        // Act
        var processing = service.ProcessAsync(command, CancellationToken.None);

        // Assert
        client.Verify(x => x.SendAsync(It.IsAny<EmploymentCheckRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        saveCompleted.SetResult();
        await processing;

        repository.Verify(x => x.SaveVerificationAsync(It.IsAny<LearnerEmploymentVerification>(), CancellationToken.None), Times.Once);
        client.Verify(x => x.SendAsync(It.IsAny<EmploymentCheckRequest>(), CancellationToken.None), Times.Once);
        var verification = saved!;
        var link = verification.LearnerEmploymentChecks.Single();
        var check = link.Detail;
        Assert.Multiple(() =>
        {
            Assert.That(verification.Detail.ExternalCorrelationId, Is.EqualTo(command.CorrelationId));
            Assert.That(verification.Detail.Type, Is.EqualTo(EmploymentVerificationType.NonEmployment));
            Assert.That(verification.Detail.Status, Is.EqualTo(EmploymentVerificationStatus.InProgress));
            Assert.That(verification.Detail.RetryCount, Is.Zero);
            Assert.That(verification.Detail.StartDate, Is.EqualTo(DateOnly.FromDateTime(command.StartDate)));
            Assert.That(verification.Detail.DurationInDays, Is.EqualTo(expectedDuration));
            Assert.That(verification.Detail.Reference, Is.EqualTo(command.Reference));
            Assert.That(verification.UniqueLearnerNumber, Is.EqualTo(command.ULN));
            Assert.That(verification.EmployerAccountId, Is.EqualTo(command.EmployerAccountIdentifier));
            Assert.That(verification.ApprenticeshipId, Is.EqualTo(command.ApprenticeshipId));
            Assert.That(link.UniqueLearnerNumber, Is.EqualTo(command.ULN));
            Assert.That(link.EmployerAccountId, Is.EqualTo(command.EmployerAccountIdentifier));
            Assert.That(check.CheckCorrelationId, Is.Not.EqualTo(command.CorrelationId).And.Not.EqualTo(Guid.Empty));
            Assert.That(sent!.CorrelationId, Is.EqualTo(check.CheckCorrelationId));
            Assert.That(sent.EndDate, Is.EqualTo(command.StartDate.AddDays(expectedDuration)));
            Assert.That(check.StartDate, Is.EqualTo(verification.Detail.StartDate));
            Assert.That(check.EndDate, Is.EqualTo(DateOnly.FromDateTime(sent.EndDate)));
            Assert.That(check.Reference, Is.EqualTo(command.Reference));
            Assert.That(check.RequestTime, Is.EqualTo(sent.CreatedOn));
            Assert.That(check.Status, Is.EqualTo((byte)CheckStatus.InProgress));
        });
    }

    [Test]
    public async Task ProcessAsync_DoesNotResubmitExistingVerification()
    {
        repository.Setup(x => x.VerificationExists(command.CorrelationId, CancellationToken.None)).ReturnsAsync(true);
        repository.Setup(x => x.GetTerminalFailureForInitialRequestAsync(command.CorrelationId, default))
            .ReturnsAsync((VerifyNotEmployedFailed?)null);

        await service.ProcessAsync(command, CancellationToken.None);

        repository.Verify(x => x.VerificationExists(command.CorrelationId, CancellationToken.None), Times.Once);
        repository.Verify(x => x.GetTerminalFailureForInitialRequestAsync(command.CorrelationId, default), Times.Once);
        repository.VerifyNoOtherCalls();
        client.VerifyNoOtherCalls();
    }

    [Test]
    public async Task ProcessAsync_PropagatesCancellationTokenToAllOperations()
    {
        // Arrange
        using var source = new CancellationTokenSource();
        var token = source.Token;
        repository.Setup(x => x.VerificationExists(command.CorrelationId, token)).ReturnsAsync(false);
        repository.Setup(x => x.SaveVerificationAsync(It.IsAny<LearnerEmploymentVerification>(), token)).Returns(Task.CompletedTask);
        client.Setup(x => x.SendAsync(It.IsAny<EmploymentCheckRequest>(), token)).Returns(Task.CompletedTask);

        // Act
        await service.ProcessAsync(command, token);

        // Assert
        repository.VerifyAll();
        client.VerifyAll();
    }

    [Test]
    public void ProcessAsync_DoesNotStartWhenAlreadyCancelled()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();

        Assert.ThrowsAsync<OperationCanceledException>(() => service.ProcessAsync(command, source.Token));

        repository.VerifyNoOtherCalls();
        client.VerifyNoOtherCalls();
    }

    [Test]
    public void ProcessAsync_SaveFailurePreventsSend()
    {
        // Arrange
        var failure = new InvalidOperationException("Save failed");
        repository.Setup(x => x.VerificationExists(command.CorrelationId, CancellationToken.None)).ReturnsAsync(false);
        repository.Setup(x => x.SaveVerificationAsync(It.IsAny<LearnerEmploymentVerification>(), CancellationToken.None)).ThrowsAsync(failure);

        // Act and Assert
        var thrown = Assert.ThrowsAsync<InvalidOperationException>(() => service.ProcessAsync(command, CancellationToken.None));

        Assert.That(thrown, Is.SameAs(failure));
        client.VerifyNoOtherCalls();
    }

    [TestCase(HttpStatusCode.BadRequest)]
    [TestCase(HttpStatusCode.Unauthorized)]
    [TestCase(HttpStatusCode.Forbidden)]
    [TestCase(HttpStatusCode.NotFound)]
    [TestCase(HttpStatusCode.TooManyRequests)]
    [TestCase(HttpStatusCode.InternalServerError)]
    [TestCase(HttpStatusCode.ServiceUnavailable)]
    public async Task ProcessAsync_SchedulesFailureForEveryHttpErrorStatus(HttpStatusCode status)
    {
        var saved = ArrangeInitialSubmission(new HttpRequestException("Response details", null, status));
        var reason = $"Registration failed (HTTP {(int)status})";
        var persistence = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        repository.Setup(x => x.TryRecordCheckFailureAsync(It.IsAny<Guid>(), reason, Now.UtcDateTime,
            Now.UtcDateTime.AddDays(DelayDays), MaximumRetries, default)).Returns(persistence.Task);
        repository.Setup(x => x.GetTerminalFailureForCheckAsync(It.IsAny<Guid>(), default))
            .ReturnsAsync((VerifyNotEmployedFailed?)null);

        var processing = service.ProcessAsync(command, default);
        Assert.That(processing.IsCompleted, Is.False);
        persistence.SetResult(true);
        await processing;

        repository.Verify(x => x.TryRecordCheckFailureAsync(saved().LearnerEmploymentChecks.Single().Detail.CheckCorrelationId,
            reason, Now.UtcDateTime, Now.UtcDateTime.AddDays(DelayDays), MaximumRetries, default), Times.Once);
        Assert.That(saved().Detail.ExternalCorrelationId, Is.EqualTo(command.CorrelationId));
        Assert.That(saved().Detail.RetryCount, Is.Zero);

        repository.Setup(x => x.VerificationExists(command.CorrelationId, default)).ReturnsAsync(true);
        repository.Setup(x => x.GetTerminalFailureForInitialRequestAsync(command.CorrelationId, default))
            .ReturnsAsync((VerifyNotEmployedFailed?)null);
        await service.ProcessAsync(command, default);
        client.Verify(x => x.SendAsync(It.IsAny<EmploymentCheckRequest>(), default), Times.Once);
        repository.Verify(x => x.SaveVerificationAsync(It.IsAny<LearnerEmploymentVerification>(), default), Times.Once);
    }

    private static IEnumerable<TestCaseData> RegistrationExceptions()
    {
        yield return new TestCaseData(new HttpRequestException(HttpRequestError.ConnectionError, "Connection reset"), "ConnectionError");
        yield return new TestCaseData(new TaskCanceledException("Timeout", new TimeoutException()), "TaskCanceledException");
        yield return new TestCaseData(new InvalidOperationException("Configuration error"), "InvalidOperationException");
        yield return new TestCaseData(new System.Security.Authentication.AuthenticationException("Authentication error"), "AuthenticationException");
        yield return new TestCaseData(new OverflowException("Invalid employer account"), "OverflowException");
    }

    [TestCaseSource(nameof(RegistrationExceptions))]
    public async Task ProcessAsync_SchedulesFailureForRegistrationExceptions(Exception exception, string reason)
    {
        ArrangeInitialSubmission(exception);
        repository.Setup(x => x.TryRecordCheckFailureAsync(It.IsAny<Guid>(), $"Registration failed ({reason})",
            Now.UtcDateTime, Now.UtcDateTime.AddDays(DelayDays), MaximumRetries, default)).ReturnsAsync(true);
        repository.Setup(x => x.GetTerminalFailureForCheckAsync(It.IsAny<Guid>(), default))
            .ReturnsAsync((VerifyNotEmployedFailed?)null);

        await service.ProcessAsync(command, default);

        repository.VerifyAll();
    }

    [Test]
    public void ProcessAsync_PropagatesHostCancellationWithoutRecordingFailure()
    {
        using var source = new CancellationTokenSource();
        ArrangeInitialSubmission(new OperationCanceledException(source.Token), source.Token, source.Cancel);

        Assert.ThrowsAsync<OperationCanceledException>(() => service.ProcessAsync(command, source.Token));
        Assert.That(source.IsCancellationRequested, Is.True);
    }

    [Test]
    public void ProcessAsync_PropagatesFailurePersistenceErrors()
    {
        ArrangeInitialSubmission(new HttpRequestException("Rejected", null, HttpStatusCode.BadRequest));
        var error = new InvalidOperationException("SQL update failed");
        repository.Setup(x => x.TryRecordCheckFailureAsync(It.IsAny<Guid>(), "Registration failed (HTTP 400)",
            Now.UtcDateTime, Now.UtcDateTime.AddDays(DelayDays), MaximumRetries, default)).ThrowsAsync(error);

        Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => service.ProcessAsync(command, default)), Is.SameAs(error));
        client.Verify(x => x.SendAsync(It.IsAny<EmploymentCheckRequest>(), default), Times.Once);
    }

    [Test]
    public async Task ProcessAsync_RedeliveredCommandPublishesTerminalRegistrationFailureWithoutResubmitting()
    {
        const string reason = "Registration failed (HTTP 400)";
        ArrangeInitialSubmission(new HttpRequestException("Rejected", null, HttpStatusCode.BadRequest));
        var clock = new Mock<TimeProvider>();
        clock.Setup(x => x.GetUtcNow()).Returns(Now);
        service = new VerifyNotEmployedService(repository.Object, factory, client.Object, publisher.Object,
            new EmploymentCheckRetryOptions(0, DelayDays), clock.Object, NullLogger<VerifyNotEmployedService>.Instance);
        repository.Setup(x => x.TryRecordCheckFailureAsync(It.IsAny<Guid>(), reason, Now.UtcDateTime,
            Now.UtcDateTime.AddDays(DelayDays), 0, default)).ReturnsAsync(true);
        var failure = new VerifyNotEmployedFailed { CorrelationId = command.CorrelationId, FailureReason = reason };
        repository.Setup(x => x.GetTerminalFailureForCheckAsync(It.IsAny<Guid>(), default)).ReturnsAsync(failure);
        var publishError = new InvalidOperationException("Service Bus unavailable");
        publisher.SetupSequence(x => x.PublishAsync(failure, default, true))
            .ThrowsAsync(publishError).Returns(Task.CompletedTask);

        Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => service.ProcessAsync(command, default)), Is.SameAs(publishError));
        repository.Setup(x => x.VerificationExists(command.CorrelationId, default)).ReturnsAsync(true);
        repository.Setup(x => x.GetTerminalFailureForInitialRequestAsync(command.CorrelationId, default)).ReturnsAsync(failure);
        await service.ProcessAsync(command, default);

        publisher.Verify(x => x.PublishAsync(failure, default, true), Times.Exactly(2));
        client.Verify(x => x.SendAsync(It.IsAny<EmploymentCheckRequest>(), default), Times.Once);
    }

    private Func<LearnerEmploymentVerification> ArrangeInitialSubmission(Exception error, CancellationToken token = default,
        Action? duringSend = null)
    {
        LearnerEmploymentVerification? saved = null;
        repository.Setup(x => x.VerificationExists(command.CorrelationId, token)).ReturnsAsync(false);
        repository.Setup(x => x.SaveVerificationAsync(It.IsAny<LearnerEmploymentVerification>(), token))
            .Callback<LearnerEmploymentVerification, CancellationToken>((verification, _) => saved = verification)
            .Returns(Task.CompletedTask);
        client.Setup(x => x.SendAsync(It.IsAny<EmploymentCheckRequest>(), token)).Returns(() =>
        {
            duringSend?.Invoke();
            return Task.FromException(error);
        });
        return () => saved!;
    }
}
