using Notif.Core.Entities;
using Notif.Core.Interfaces;

namespace Notif.Core.Email;

public interface IEmailOutboxStore
{
    Task<EmailOutboxMessage?> ClaimNextAsync(DateTime nowUtc, CancellationToken cancellationToken);
    Task SaveAsync(EmailOutboxMessage message, CancellationToken cancellationToken);
}

public enum EmailOutboxOutcome
{
    Idle,
    Sent,
    RetryScheduled,
    GivenUp,
}

public sealed record EmailOutboxResult(EmailOutboxOutcome Outcome, Guid? MessageId, string? Error);

public sealed class EmailOutboxProcessor(IEmailOutboxStore store, INotificationService sender)
{
    public async Task<EmailOutboxResult> ProcessNextAsync(DateTime nowUtc, CancellationToken cancellationToken)
    {
        var message = await store.ClaimNextAsync(nowUtc, cancellationToken);
        if (message is null)
            return new EmailOutboxResult(EmailOutboxOutcome.Idle, null, null);

        try
        {
            await sender.SendAsync(message.ToOutgoingEmail(), cancellationToken);

            message.MarkSent(nowUtc);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            message.RecordFailure(ex.Message, nowUtc);
        }

        await store.SaveAsync(message, cancellationToken);

        return message.Status switch
        {
            EmailOutboxStatus.Sent => new EmailOutboxResult(EmailOutboxOutcome.Sent, message.Id, null),
            EmailOutboxStatus.Failed => new EmailOutboxResult(EmailOutboxOutcome.GivenUp, message.Id, message.LastError),
            _ => new EmailOutboxResult(EmailOutboxOutcome.RetryScheduled, message.Id, message.LastError),
        };
    }
}
