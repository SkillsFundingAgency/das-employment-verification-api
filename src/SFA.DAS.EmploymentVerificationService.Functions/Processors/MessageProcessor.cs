using System.Text.Json;

namespace SFA.DAS.EmploymentVerificationService.Functions.Processors;

public abstract class MessageProcessor<TMessage> : IMessageProcessor where TMessage : class
{
    public Task ProcessAsync(BinaryData body, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var json = body.ToMemory().Span;
        if (json is [0xEF, 0xBB, 0xBF, ..])
        {
            json = json[3..];
        }

        var message = JsonSerializer.Deserialize<TMessage>(json, MessageProcessorJson.Options)
            ?? throw new JsonException("Invalid message body.");

        return ProcessAsync(message, cancellationToken);
    }

    protected abstract Task ProcessAsync(TMessage message, CancellationToken cancellationToken);
}

internal static class MessageProcessorJson
{
    internal static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };
}
