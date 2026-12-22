using System.Net;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;
using Microsoft.Extensions.Logging;
using SFA.DAS.EmploymentVerificationService.Application.Services;
using SFA.DAS.EmploymentVerificationService.Messages.Learner.Commands;

namespace SFA.DAS.EmploymentVerificationService.Functions.Triggers;

public sealed class VerifyNotEmployedHttpTrigger(
    IMessagePublisher publisher,
    ILogger<VerifyNotEmployedHttpTrigger> logger)
{
    private static readonly JsonSerializerOptions RequestOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    [Function(nameof(VerifyNotEmployedHttpTrigger))]
    public async Task<HttpResponseData> Run(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "verify-not-employed")] HttpRequestData request,
        CancellationToken cancellationToken)
    {
        VerifyNotEmployed? command;
        try
        {
            command = await JsonSerializer.DeserializeAsync<VerifyNotEmployed>(request.Body, RequestOptions, cancellationToken);
        }
        catch (JsonException)
        {
            return await Respond(request, HttpStatusCode.BadRequest, new { error = "Expected a valid VerifyNotEmployed JSON object." }, cancellationToken);
        }

        if (command is null || command.CorrelationId == Guid.Empty || command.ULN <= 0 ||
            command.ApprenticeshipId <= 0 || command.EmployerAccountIdentifier <= 0 ||
            command.StartDate == default || command.DurationInDays < 0 ||
            (command.DurationInDays == 0 ? 30 : command.DurationInDays) > (DateTime.MaxValue - command.StartDate).Days)
        {
            return await Respond(request, HttpStatusCode.BadRequest, new
            {
                error = "Supply a non-empty CorrelationId, positive identifiers, and a valid StartDate and DurationInDays."
            }, cancellationToken);
        }

        try
        {
            await publisher.PublishAsync(command, cancellationToken);
        }
        catch (ServiceBusException exception)
        {
            logger.LogError(exception, "Could not publish VerifyNotEmployed for {CorrelationId}", command.CorrelationId);
            return await Respond(request, HttpStatusCode.ServiceUnavailable,
                new { error = "Could not publish VerifyNotEmployed." }, cancellationToken);
        }

        return await Respond(request, HttpStatusCode.Accepted, new { correlationId = command.CorrelationId }, cancellationToken);
    }

    private static async Task<HttpResponseData> Respond(
        HttpRequestData request, HttpStatusCode status, object body, CancellationToken cancellationToken)
    {
        var response = request.CreateResponse(status);
        response.Headers.Add("Content-Type", "application/json; charset=utf-8");
        await JsonSerializer.SerializeAsync(response.Body, body, cancellationToken: cancellationToken);
        return response;
    }
}
