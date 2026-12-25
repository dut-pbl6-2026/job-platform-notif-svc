using Microsoft.EntityFrameworkCore;
using Notif.Core.Email;
using Notif.Core.Entities;
using Notif.Infrastructure.Data;

namespace Notif.Infrastructure.Services;

public sealed class EfEmailOutboxStore(NotifDbContext db) : IEmailOutboxStore
{
    public async Task<EmailOutboxMessage?> ClaimNextAsync(DateTime nowUtc, CancellationToken cancellationToken)
    {
        var candidate = await db.EmailOutboxMessages
            .Where(message => message.Status == EmailOutboxStatus.Pending
                              && message.NextAttemptAtUtc <= nowUtc)
            .OrderBy(message => message.NextAttemptAtUtc)
            .FirstOrDefaultAsync(cancellationToken);

        if (candidate is null)
            return null;

        candidate.Lease(nowUtc);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return null;
        }

        return candidate;
    }

    public async Task SaveAsync(EmailOutboxMessage message, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another worker owns the row now; its result is the truth for this attempt.
        }
    }
}
