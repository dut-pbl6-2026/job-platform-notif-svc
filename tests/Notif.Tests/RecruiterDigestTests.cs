using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Notif.Core.Interfaces;
using Notif.Infrastructure.Data;
using Notif.Infrastructure.Services;
using Notif.Infrastructure.Workers;
using SharedKernel.Events;
using SharedKernel.Kafka;
using Xunit;

namespace Notif.Tests;

/// <summary>
/// Recruiters hear about new applications in one digest: application.submitted is stored, and once the
/// oldest unsent application has waited the window (30 minutes) the recruiter gets a single email that
/// lists each job with its count. A quiet recruiter gets nothing.
/// </summary>
public class RecruiterDigestTests
{
    private const string RecruiterEmail = "recruiter@example.test";
    private static readonly DateTime T0 = new(2026, 12, 24, 8, 0, 0, DateTimeKind.Utc);

    private sealed class MailLog : INotificationService
    {
        public List<(string To, string Subject, string Html, string Text)> Sent { get; } = new();

        public bool Down { get; set; }

        public Task SendAsync(string to, string subject, string htmlBody, string textBody, CancellationToken ct = default)
        {
            if (Down)
                throw new InvalidOperationException("SMTP down");
            Sent.Add((to, subject, htmlBody, textBody));
            return Task.CompletedTask;
        }
    }

    private sealed class Harness
    {
        public required RecipientProbeConsumer Consumer { get; init; }
        public required RecruiterDigestService Digest { get; init; }
        public required FakeUserEmailLookup Lookup { get; init; }
        public required MailLog Mail { get; init; }
        public required IServiceProvider Services { get; init; }
    }

    private static Harness Build(string? webBaseUrl = "https://jobs.example.test")
    {
        var lookup = new FakeUserEmailLookup();
        var mail = new MailLog();
        var services = new ServiceCollection();
        var dbName = Guid.NewGuid().ToString();
        services.AddDbContext<NotifDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddSingleton<IUserEmailLookup>(lookup);
        services.AddSingleton<INotificationService>(mail);
        var provider = services.BuildServiceProvider();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["NOTIF_BASE_URL"] = webBaseUrl })
            .Build();

        var consumer = new RecipientProbeConsumer(
            Options.Create(new KafkaOptions()), configuration, provider,
            NullLogger<ApplicationEventsConsumer>.Instance);
        var digest = new RecruiterDigestService(provider, configuration, NullLogger<RecruiterDigestService>.Instance);
        return new Harness { Consumer = consumer, Digest = digest, Lookup = lookup, Mail = mail, Services = provider };
    }

    private static string Submitted(Guid recruiterId, Guid jobId, string title, DateTime at, Guid? applicationId = null) =>
        JsonSerializer.Serialize(
            EventEnvelope<ApplicationSubmittedEvent>.Create(
                ApplicationEventTypes.Submitted,
                new ApplicationSubmittedEvent(applicationId ?? Guid.NewGuid(), jobId, title, Guid.NewGuid(), at, recruiterId)),
            KafkaJson.Options);

    [Fact]
    public async Task A_new_application_is_held_for_the_digest_not_mailed_at_once()
    {
        var h = Build();
        var recruiter = Guid.NewGuid();
        h.Lookup.Users[recruiter] = RecruiterEmail;

        var outcome = await h.Consumer.HandleAsync(Submitted(recruiter, Guid.NewGuid(), "Backend Dev", T0));
        var sent = await h.Digest.SendDueAsync(T0.AddMinutes(10), CancellationToken.None);

        Assert.Equal(MessageOutcome.Handled, outcome);
        Assert.Equal(0, sent);
        Assert.Empty(h.Mail.Sent);
    }

    [Fact]
    public async Task After_the_window_the_recruiter_gets_one_email_with_each_job_and_its_count()
    {
        var h = Build();
        var recruiter = Guid.NewGuid();
        h.Lookup.Users[recruiter] = RecruiterEmail;
        var backend = Guid.NewGuid();
        var tester = Guid.NewGuid();
        await h.Consumer.HandleAsync(Submitted(recruiter, backend, "Backend Dev", T0));
        await h.Consumer.HandleAsync(Submitted(recruiter, backend, "Backend Dev", T0.AddMinutes(5)));
        await h.Consumer.HandleAsync(Submitted(recruiter, tester, "QA Tester", T0.AddMinutes(20)));

        var sent = await h.Digest.SendDueAsync(T0.AddMinutes(30), CancellationToken.None);

        Assert.Equal(1, sent);
        var mail = Assert.Single(h.Mail.Sent);
        Assert.Equal(RecruiterEmail, mail.To);
        Assert.Equal("3 new applications", mail.Subject);
        Assert.Contains("Backend Dev: 2 new applications", mail.Text);
        Assert.Contains("QA Tester: 1 new application", mail.Text);
        Assert.Contains($"https://jobs.example.test/recruiter/jobs/{backend}/applications", mail.Html);
    }

    [Fact]
    public async Task A_sent_digest_is_not_sent_again_and_later_applications_wait_for_the_next_one()
    {
        var h = Build();
        var recruiter = Guid.NewGuid();
        h.Lookup.Users[recruiter] = RecruiterEmail;
        await h.Consumer.HandleAsync(Submitted(recruiter, Guid.NewGuid(), "Backend Dev", T0));
        await h.Digest.SendDueAsync(T0.AddMinutes(30), CancellationToken.None);

        await h.Consumer.HandleAsync(Submitted(recruiter, Guid.NewGuid(), "QA Tester", T0.AddMinutes(31)));
        var early = await h.Digest.SendDueAsync(T0.AddMinutes(40), CancellationToken.None);
        var later = await h.Digest.SendDueAsync(T0.AddMinutes(61), CancellationToken.None);

        Assert.Equal(0, early);
        Assert.Equal(1, later);
        Assert.Equal(2, h.Mail.Sent.Count);
        Assert.Contains("QA Tester", h.Mail.Sent[1].Text);
        Assert.DoesNotContain("Backend Dev", h.Mail.Sent[1].Text);
    }

    [Fact]
    public async Task A_replayed_event_is_counted_once()
    {
        var h = Build();
        var recruiter = Guid.NewGuid();
        h.Lookup.Users[recruiter] = RecruiterEmail;
        var applicationId = Guid.NewGuid();
        var job = Guid.NewGuid();
        await h.Consumer.HandleAsync(Submitted(recruiter, job, "Backend Dev", T0, applicationId));
        var replay = await h.Consumer.HandleAsync(Submitted(recruiter, job, "Backend Dev", T0, applicationId));

        await h.Digest.SendDueAsync(T0.AddMinutes(30), CancellationToken.None);

        Assert.Equal(MessageOutcome.Handled, replay);
        Assert.Equal("1 new application", Assert.Single(h.Mail.Sent).Subject);
    }

    [Fact]
    public async Task Each_recruiter_gets_their_own_digest()
    {
        var h = Build();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        h.Lookup.Users[first] = "first@example.test";
        h.Lookup.Users[second] = "second@example.test";
        await h.Consumer.HandleAsync(Submitted(first, Guid.NewGuid(), "Backend Dev", T0));
        await h.Consumer.HandleAsync(Submitted(second, Guid.NewGuid(), "QA Tester", T0));

        var sent = await h.Digest.SendDueAsync(T0.AddMinutes(30), CancellationToken.None);

        Assert.Equal(2, sent);
        Assert.Equal(new[] { "first@example.test", "second@example.test" }, h.Mail.Sent.Select(m => m.To).Order());
    }

    [Fact]
    public async Task An_event_without_a_recruiter_is_skipped_as_before()
    {
        var h = Build();

        var outcome = await h.Consumer.HandleAsync(ApplicantEvents.Submitted(Guid.NewGuid(), Guid.NewGuid()));
        var sent = await h.Digest.SendDueAsync(T0.AddDays(1), CancellationToken.None);

        Assert.Equal(MessageOutcome.Skip, outcome);
        Assert.Equal(0, sent);
    }

    [Fact]
    public async Task Lookup_or_smtp_failures_keep_the_applications_for_the_next_run()
    {
        var h = Build();
        var recruiter = Guid.NewGuid();
        h.Lookup.Users[recruiter] = RecruiterEmail;
        await h.Consumer.HandleAsync(Submitted(recruiter, Guid.NewGuid(), "Backend Dev", T0));

        h.Lookup.Unavailable = true;
        Assert.Equal(0, await h.Digest.SendDueAsync(T0.AddMinutes(30), CancellationToken.None));
        h.Lookup.Unavailable = false;
        h.Mail.Down = true;
        Assert.Equal(0, await h.Digest.SendDueAsync(T0.AddMinutes(31), CancellationToken.None));
        h.Mail.Down = false;

        Assert.Equal(1, await h.Digest.SendDueAsync(T0.AddMinutes(32), CancellationToken.None));
        Assert.Single(h.Mail.Sent);
    }

    [Fact]
    public async Task A_recruiter_auth_svc_does_not_know_is_dropped_without_mail()
    {
        var h = Build();
        await h.Consumer.HandleAsync(Submitted(Guid.NewGuid(), Guid.NewGuid(), "Backend Dev", T0));

        Assert.Equal(0, await h.Digest.SendDueAsync(T0.AddMinutes(30), CancellationToken.None));
        Assert.Equal(0, await h.Digest.SendDueAsync(T0.AddMinutes(31), CancellationToken.None));
        using var scope = h.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<NotifDbContext>();
        Assert.All(await db.RecruiterApplicationNotices.ToListAsync(), n => Assert.NotNull(n.DigestedAt));
        Assert.Empty(h.Mail.Sent);
    }

    [Fact]
    public async Task Without_a_web_address_the_email_names_the_page_instead_of_linking()
    {
        var h = Build(webBaseUrl: null);
        var recruiter = Guid.NewGuid();
        h.Lookup.Users[recruiter] = RecruiterEmail;
        await h.Consumer.HandleAsync(Submitted(recruiter, Guid.NewGuid(), "Backend Dev", T0));

        await h.Digest.SendDueAsync(T0.AddMinutes(30), CancellationToken.None);

        var mail = Assert.Single(h.Mail.Sent);
        Assert.DoesNotContain("href", mail.Html);
        Assert.Contains("Tin tuyển dụng", mail.Text);
    }
}
