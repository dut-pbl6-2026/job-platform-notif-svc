using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Notif.Api.Endpoints;
using Notif.Core.Interfaces;
using Notif.Core.Templates;
using Notif.Infrastructure.Data;
using Notif.Infrastructure.Services;
using Xunit;

namespace Notif.Tests;

/// <summary>The Telegram webhook is authenticated by its secret header (TELE-01-05).</summary>
public class TelegramWebhookEndpointTests
{
    private const string Secret = "expected-secret";

    private sealed class FakeTelegramSender : ITelegramSender
    {
        public long? ChatId { get; private set; }
        public string? Text { get; private set; }

        public Task SendMessageAsync(long chatId, string text, CancellationToken ct = default)
        {
            ChatId = chatId;
            Text = text;
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("wrong-secret")]
    public async Task WrongOrMissingSecret_Returns401AndProcessesNothing(string? header)
    {
        var result = await TelegramWebhookEndpoint.HandleAsync(
            header,
            Secret,
            "{\"update_id\":1}",
            null!,
            CancellationToken.None);

        Assert.Equal(401, ((IStatusCodeHttpResult)result).StatusCode);
    }

    [Fact]
    public async Task UnconfiguredSecret_Returns401()
    {
        var result = await TelegramWebhookEndpoint.HandleAsync(
            "anything",
            null,
            "{}",
            null!,
            CancellationToken.None);

        Assert.Equal(401, ((IStatusCodeHttpResult)result).StatusCode);
    }

    [Fact]
    public async Task HostedWebhook_WithValidSecret_DispatchesTheUpdate()
    {
        var sender = new FakeTelegramSender();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDbContext<NotifDbContext>(
            options => options.UseInMemoryDatabase("telegram_" + Guid.NewGuid()));
        builder.Services.AddSingleton<ITelegramSender>(sender);
        builder.Services.AddScoped<TelegramUpdateHandler>();

        await using var app = builder.Build();
        app.MapPost("/api/notifications/telegram/webhook", async (HttpContext ctx, TelegramUpdateHandler handler) =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var body = await reader.ReadToEndAsync();
            return await TelegramWebhookEndpoint.HandleAsync(
                ctx.Request.Headers[TelegramWebhookEndpoint.SecretHeader].FirstOrDefault(),
                Secret,
                body,
                handler,
                ctx.RequestAborted);
        });
        await app.StartAsync();

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/notifications/telegram/webhook")
        {
            Content = new StringContent(
                """{"update_id":1,"message":{"message_id":1,"chat":{"id":12345},"text":"/help"}}""",
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Add(TelegramWebhookEndpoint.SecretHeader, Secret);

        var response = await app.GetTestClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(12345, sender.ChatId);
        Assert.Equal(TelegramMessages.Help, sender.Text);
    }
}
