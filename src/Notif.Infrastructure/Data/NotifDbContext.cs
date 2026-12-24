using Microsoft.EntityFrameworkCore;
using Notif.Core.Entities;

namespace Notif.Infrastructure.Data;

public class NotifDbContext : DbContext
{
    public DbSet<NotificationLog> NotificationLogs => Set<NotificationLog>();

    public DbSet<TelegramSubscription> TelegramSubscriptions => Set<TelegramSubscription>();

    public DbSet<RecruiterApplicationNotice> RecruiterApplicationNotices => Set<RecruiterApplicationNotice>();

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
    }
}
