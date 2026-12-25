using SharedKernel;

namespace Notif.Core.Entities;

public class InboundEmailReceipt : Entity
{
    public const int ProviderMessageIdMaxLength = 256;

    public string ProviderMessageId { get; private set; } = "";
    public Guid? ThreadId { get; private set; }
    public DateTime ReceivedAtUtc { get; private set; }

    private InboundEmailReceipt() { }

    public InboundEmailReceipt(string providerMessageId, Guid? threadId, DateTime receivedAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerMessageId);

        ProviderMessageId = providerMessageId.Trim();
        if (ProviderMessageId.Length > ProviderMessageIdMaxLength)
            throw new ArgumentException(
                $"ProviderMessageId cannot exceed {ProviderMessageIdMaxLength} characters.",
                nameof(providerMessageId));

        ThreadId = threadId;
        ReceivedAtUtc = receivedAtUtc;
    }
}
