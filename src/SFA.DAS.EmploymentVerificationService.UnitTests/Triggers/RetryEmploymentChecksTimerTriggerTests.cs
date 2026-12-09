using System.Reflection;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using SFA.DAS.EmploymentVerificationService.Application.Extensions;
using SFA.DAS.EmploymentVerificationService.Application.Persistence;
using SFA.DAS.EmploymentVerificationService.Application.Services;
using SFA.DAS.EmploymentVerificationService.Functions.Triggers;

namespace SFA.DAS.EmploymentVerificationService.UnitTests.Triggers;

[TestFixture]
public class RetryEmploymentChecksTimerTriggerTests
{
    private Mock<IEmploymentCheckRepository> repository = null!;
    private Mock<IEmploymentCheckClient> client = null!;

    [SetUp]
    public void SetUp()
    {
        repository = new Mock<IEmploymentCheckRepository>(MockBehavior.Strict);
        client = new Mock<IEmploymentCheckClient>(MockBehavior.Strict);
    }

    [TestCase("17", 17)]
    [TestCase(null, 50)]
    public async Task Run_UsesConfiguredOrDefaultBatchSizeAndForwardsCancellation(string? configured, int expected)
    {
        using var cancellation = new CancellationTokenSource();
        using var provider = BuildServices(configured);
        using var scope = provider.CreateScope();
        var trigger = ActivatorUtilities.CreateInstance<RetryEmploymentChecksTimerTrigger>(scope.ServiceProvider);
        repository.Setup(x => x.GetDueRetriesAsync(It.IsAny<DateTime>(),
                EmploymentCheckRetryOptions.DefaultMaximumRetries, expected, cancellation.Token))
            .ReturnsAsync([]);

        await trigger.Run(new TimerInfo { IsPastDue = true }, cancellation.Token);

        repository.Verify(x => x.GetDueRetriesAsync(It.IsAny<DateTime>(),
            EmploymentCheckRetryOptions.DefaultMaximumRetries, expected, cancellation.Token), Times.Once);
        repository.VerifyNoOtherCalls();
        client.VerifyNoOtherCalls();
    }

    [Test]
    public void Run_PropagatesApplicationServiceFailure()
    {
        using var provider = BuildServices(null);
        using var scope = provider.CreateScope();
        var trigger = ActivatorUtilities.CreateInstance<RetryEmploymentChecksTimerTrigger>(scope.ServiceProvider);
        var error = new InvalidOperationException("Retry processing failed");
        repository.Setup(x => x.GetDueRetriesAsync(It.IsAny<DateTime>(),
            EmploymentCheckRetryOptions.DefaultMaximumRetries, 50, default)).ThrowsAsync(error);

        Assert.That(Assert.ThrowsAsync<InvalidOperationException>(() => trigger.Run(new TimerInfo(), default)),
            Is.SameAs(error));
        repository.Verify(x => x.GetDueRetriesAsync(It.IsAny<DateTime>(),
            EmploymentCheckRetryOptions.DefaultMaximumRetries, 50, default), Times.Once);
    }

    [Test]
    public void Run_PropagatesCancellationFromApplicationService()
    {
        using var cancellation = new CancellationTokenSource();
        using var provider = BuildServices(null);
        using var scope = provider.CreateScope();
        var trigger = ActivatorUtilities.CreateInstance<RetryEmploymentChecksTimerTrigger>(scope.ServiceProvider);
        cancellation.Cancel();

        var error = Assert.CatchAsync<OperationCanceledException>(() => trigger.Run(new TimerInfo(), cancellation.Token));

        Assert.That(error!.CancellationToken, Is.EqualTo(cancellation.Token));
        repository.VerifyNoOtherCalls();
        client.VerifyNoOtherCalls();
    }

    [TestCase("0")]
    [TestCase("-1")]
    [TestCase("invalid")]
    public void Run_RejectsInvalidBatchSizeBeforeProcessing(string configured)
    {
        using var provider = BuildServices(configured);
        using var scope = provider.CreateScope();
        var trigger = ActivatorUtilities.CreateInstance<RetryEmploymentChecksTimerTrigger>(scope.ServiceProvider);

        var error = Assert.ThrowsAsync<InvalidOperationException>(() => trigger.Run(new TimerInfo(), default));

        Assert.That(error!.Message, Does.Contain("EmploymentCheckRetryBatchSize"));
        repository.VerifyNoOtherCalls();
        client.VerifyNoOtherCalls();
    }

    [Test]
    public void Run_UsesConfiguredScheduleAndDoesNotRunOnStartup()
    {
        var run = typeof(RetryEmploymentChecksTimerTrigger).GetMethod(nameof(RetryEmploymentChecksTimerTrigger.Run))!;
        var binding = run.GetParameters()[0].GetCustomAttribute<TimerTriggerAttribute>()!;

        Assert.Multiple(() =>
        {
            Assert.That(run.GetCustomAttribute<FunctionAttribute>()!.Name, Is.EqualTo("RetryEmploymentChecksTimerTrigger"));
            Assert.That(binding.Schedule, Is.EqualTo("%EmploymentCheckRetrySchedule%"));
            Assert.That(binding.RunOnStartup, Is.False);
        });
    }

    private ServiceProvider BuildServices(string? batchSize)
    {
        var configuration = new ConfigurationBuilder();
        if (batchSize is not null)
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["EmploymentCheckRetryBatchSize"] = batchSize });
        }

        return new ServiceCollection()
            .AddApplication()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration.Build())
            .AddSingleton(new EmploymentCheckRetryOptions(EmploymentCheckRetryOptions.DefaultMaximumRetries,
                EmploymentCheckRetryOptions.DefaultDelayDays))
            .AddScoped(_ => repository.Object)
            .AddScoped(_ => client.Object)
            .AddScoped(_ => Mock.Of<IMessagePublisher>(MockBehavior.Strict))
            .BuildServiceProvider(validateScopes: true);
    }
}
