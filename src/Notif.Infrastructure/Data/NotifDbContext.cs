using Microsoft.EntityFrameworkCore;
using Notif.Core.Entities;

namespace Notif.Infrastructure.Data;

public class NotifDbContext : DbContext
{
    public DbSet<NotificationLog> NotificationLogs => Set<NotificationLog>();

    public DbSet<TelegramSubscription> TelegramSubscriptions => Set<TelegramSubscription>();

    public DbSet<RecruiterApplicationNotice> RecruiterApplicationNotices => Set<RecruiterApplicationNotice>();

    public DbSet<EmailThread> EmailThreads => Set<EmailThread>();

    public DbSet<EmailThreadParticipant> EmailThreadParticipants => Set<EmailThreadParticipant>();

    public DbSet<EmailMessage> EmailMessages => Set<EmailMessage>();

    public DbSet<StoredEmailAttachment> EmailAttachments => Set<StoredEmailAttachment>();

    public DbSet<EmailOutboxMessage> EmailOutboxMessages => Set<EmailOutboxMessage>();

    public DbSet<InboundEmailReceipt> InboundEmailReceipts => Set<InboundEmailReceipt>();

    public NotifDbContext(DbContextOptions<NotifDbContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<NotificationLog>(b =>
        {
            b.ToTable("notification_logs");
            b.HasKey(e => e.Id);
            b.HasIndex(e => new { e.ApplicationId, e.EventType, e.IdempotencyKey }).IsUnique();
            b.Property(e => e.EventType).HasMaxLength(64).IsRequired();
            b.Property(e => e.StatusSnapshot).HasMaxLength(64).IsRequired();
            b.Property(e => e.IdempotencyKey).HasMaxLength(128).IsRequired();
            b.Property(e => e.RecipientEmail).HasMaxLength(256).IsRequired();
            b.Property(e => e.Subject).HasMaxLength(256).IsRequired();
            b.Property(e => e.TemplateName).HasMaxLength(64).IsRequired();
            b.Property(e => e.Status).HasMaxLength(16).IsRequired();
            b.Property(e => e.ErrorMessage).HasMaxLength(2000);
        });

        modelBuilder.Entity<TelegramSubscription>(b =>
        {
            b.ToTable("telegram_subscriptions");
            b.HasKey(e => e.Id);
            b.HasIndex(e => e.ChatId).IsUnique();
            b.Property(e => e.ChatId).IsRequired();
            b.Property(e => e.IsActive).IsRequired();
        });

        modelBuilder.Entity<RecruiterApplicationNotice>(b =>
        {
            b.ToTable("recruiter_application_notices");
            b.HasKey(e => e.Id);
            b.HasIndex(e => e.ApplicationId).IsUnique();
            // The digest worker reads the unsent rows of each recruiter.
            b.HasIndex(e => new { e.RecruiterId, e.DigestedAt });
            b.Property(e => e.JobTitle).HasMaxLength(RecruiterApplicationNotice.JobTitleMaxLength).IsRequired();
        });

        modelBuilder.Entity<EmailThread>(b =>
        {
            b.ToTable("email_threads");
            b.HasKey(e => e.Id);
            b.HasIndex(e => e.ApplicationId).IsUnique().HasDatabaseName("IX_email_threads_application_id");
            b.HasIndex(e => e.ReplyAlias).IsUnique().HasDatabaseName("IX_email_threads_reply_alias_unique");
            b.Property(e => e.Subject).HasMaxLength(EmailThread.SubjectMaxLength).IsRequired();
            b.Property(e => e.ReplyAlias).HasMaxLength(EmailThread.ReplyAliasMaxLength).IsRequired();
        });

        modelBuilder.Entity<EmailThreadParticipant>(b =>
        {
            b.ToTable("email_thread_participants");
            b.HasKey(e => new { e.ThreadId, e.Address });
            b.HasIndex(e => e.Address).HasDatabaseName("IX_email_thread_participants_address");
            b.Property(e => e.Address).HasMaxLength(EmailMessage.AddressMaxLength);
            b.HasOne<EmailThread>()
                .WithMany()
                .HasForeignKey(e => e.ThreadId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<EmailMessage>(b =>
        {
            b.ToTable("email_messages");
            b.HasKey(e => e.Id);
            b.HasIndex(e => e.ThreadId).HasDatabaseName("IX_email_messages_thread_id");
            b.HasIndex(e => e.MessageId).IsUnique().HasDatabaseName("IX_email_messages_message_id_unique");
            b.HasIndex(e => e.ProviderMessageId).IsUnique().HasDatabaseName("IX_email_messages_provider_message_id_unique");
            b.HasIndex(e => e.BodyExpiresAtUtc).HasDatabaseName("IX_email_messages_body_expires_at");
            b.Property(e => e.MessageId).HasMaxLength(EmailMessage.MessageIdMaxLength).IsRequired();
            b.Property(e => e.InReplyTo).HasMaxLength(EmailMessage.MessageIdMaxLength);
            b.Property(e => e.References).HasMaxLength(EmailMessage.ReferencesMaxLength);
            b.Property(e => e.FromAddress).HasMaxLength(EmailMessage.AddressMaxLength).IsRequired();
            b.Property(e => e.ToAddress).HasMaxLength(EmailMessage.AddressMaxLength).IsRequired();
            b.Property(e => e.ToAddresses).IsRequired();
            b.Property(e => e.IdempotencyKey).HasMaxLength(EmailMessage.IdempotencyKeyMaxLength);
            b.HasIndex(e => new { e.ThreadId, e.IdempotencyKey }).IsUnique().HasDatabaseName("IX_email_messages_thread_idempotency_unique");
            b.Property(e => e.Subject).HasMaxLength(EmailMessage.SubjectMaxLength).IsRequired();
            b.Property(e => e.Body).IsRequired();
            b.Property(e => e.ProviderMessageId).HasMaxLength(EmailMessage.MessageIdMaxLength);
            b.Property(e => e.Direction).HasConversion<string>().HasMaxLength(16).IsRequired();
            b.HasOne(e => e.Thread)
                .WithMany()
                .HasForeignKey(e => e.ThreadId)
                .OnDelete(DeleteBehavior.Cascade);
            b.HasMany(e => e.Attachments)
                .WithOne(e => e.Message)
                .HasForeignKey(e => e.MessageId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<StoredEmailAttachment>(b =>
        {
            b.ToTable("email_attachments");
            b.HasKey(e => e.Id);
            b.HasIndex(e => e.MessageId).HasDatabaseName("IX_email_attachments_message_id");
            b.HasIndex(e => e.StorageKey).IsUnique().HasDatabaseName("IX_email_attachments_storage_key_unique");
            b.Property(e => e.FileName).HasMaxLength(StoredEmailAttachment.FileNameMaxLength).IsRequired();
            b.Property(e => e.ContentType).HasMaxLength(StoredEmailAttachment.ContentTypeMaxLength).IsRequired();
            b.Property(e => e.StorageKey).HasMaxLength(StoredEmailAttachment.StorageKeyMaxLength).IsRequired();
        });

        modelBuilder.Entity<EmailOutboxMessage>(b =>
        {
            b.ToTable("email_outbox");
            b.HasKey(e => e.Id);
            b.HasIndex(e => e.IdempotencyKey).IsUnique().HasDatabaseName("IX_email_outbox_idempotency_key_unique");
            b.HasIndex(e => new { e.Status, e.NextAttemptAtUtc }).HasDatabaseName("IX_email_outbox_status_next_attempt");
            b.Property(e => e.IdempotencyKey).HasMaxLength(EmailOutboxMessage.IdempotencyKeyMaxLength).IsRequired();
            b.Property(e => e.ToAddress).HasMaxLength(EmailOutboxMessage.AddressMaxLength).IsRequired();
            b.Property(e => e.Subject).HasMaxLength(EmailOutboxMessage.SubjectMaxLength).IsRequired();
            b.Property(e => e.HtmlBody).IsRequired();
            b.Property(e => e.TextBody).IsRequired();
            b.Property(e => e.AttachmentFileName).HasMaxLength(EmailOutboxMessage.AttachmentFileNameMaxLength);
            b.Property(e => e.AttachmentContentType).HasMaxLength(EmailOutboxMessage.AttachmentContentTypeMaxLength);
            b.Property(e => e.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
            b.Property(e => e.LastError).HasMaxLength(EmailOutboxMessage.LastErrorMaxLength);
            b.Property(e => e.ConcurrencyStamp).IsConcurrencyToken();
            b.Property(e => e.ReplyTo).HasMaxLength(EmailOutboxMessage.AddressMaxLength);
            b.Property(e => e.MessageId).HasMaxLength(EmailMessage.MessageIdMaxLength);
            b.Property(e => e.InReplyTo).HasMaxLength(EmailMessage.MessageIdMaxLength);
            b.Property(e => e.References).HasMaxLength(EmailMessage.ReferencesMaxLength);
            b.HasIndex(e => new { e.BodyRedactedAtUtc, e.CreatedAt }).HasDatabaseName("IX_email_outbox_redaction");
        });

        modelBuilder.Entity<InboundEmailReceipt>(b =>
        {
            b.ToTable("inbound_email_receipts");
            b.HasKey(e => e.Id);
            b.HasIndex(e => e.ProviderMessageId).IsUnique().HasDatabaseName("IX_inbound_email_receipts_provider_message_id_unique");
            b.Property(e => e.ProviderMessageId).HasMaxLength(InboundEmailReceipt.ProviderMessageIdMaxLength).IsRequired();
        });
    }
}
