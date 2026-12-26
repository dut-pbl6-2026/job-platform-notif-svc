using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Notif.Api.Endpoints;
using Notif.Core.Email;
using Notif.Core.Interfaces;
using Notif.Infrastructure.Data;
using Notif.Infrastructure.Services;
using Npgsql;

namespace Notif.Tests;

/// <summary>A throwaway database on the server named by TEST_POSTGRES (default localhost:5432).</summary>
internal sealed class PostgresTestDatabase : IAsyncDisposable
{
    private static readonly string Server =
        Environment.GetEnvironmentVariable("TEST_POSTGRES")
        ?? "Host=localhost;Port=5432;Username=postgres;Password=postgres";

    private readonly string _name = "notif_email_" + Guid.NewGuid().ToString("N");

    public string ConnectionString => new NpgsqlConnectionStringBuilder(Server) { Database = _name }.ToString();

    public static async Task<PostgresTestDatabase> CreateAsync(bool migrate = true)
    {
        var database = new PostgresTestDatabase();
        await database.ExecuteOnServerAsync($"CREATE DATABASE \"{database._name}\"");
        if (migrate)
        {
            await using var db = database.Context();
            await db.Database.MigrateAsync();
        }

        return database;
    }

    public NotifDbContext Context() =>
        new(new DbContextOptionsBuilder<NotifDbContext>().UseNpgsql(ConnectionString).Options);

    public async ValueTask DisposeAsync() =>
        await ExecuteOnServerAsync($"DROP DATABASE IF EXISTS \"{_name}\" WITH (FORCE)");

    private async Task ExecuteOnServerAsync(string sql)
    {
        var maintenance = new NpgsqlConnectionStringBuilder(Server) { Database = "postgres" };
        await using var connection = new NpgsqlConnection(maintenance.ToString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}

/// <summary>
/// The three email surfaces hosted on a TestServer against PostgreSQL. A request is authenticated by
/// naming a user in <c>X-Test-User</c>; JWT validation itself is covered by the auth tests.
/// </summary>
internal sealed class EmailTestHost : IAsyncDisposable
{
    public const string InboundSecret = "inbound-test-secret";
    public const string InternalToken = "internal-test-token";
    public const string ReplyDomain = "reply.example.test";
    public const string Sender = "noreply@platform.example.test";

    private readonly PostgresTestDatabase _database;
    private readonly WebApplication _app;

    private EmailTestHost(PostgresTestDatabase database, WebApplication app, string attachmentRoot)
    {
        _database = database;
        _app = app;
        AttachmentRoot = attachmentRoot;
        Client = app.GetTestClient();
    }

    public HttpClient Client { get; }
    public string AttachmentRoot { get; }
    public FakeUserEmailLookup Users { get; } = new();
    public IConfiguration Config => _app.Configuration;

    public static async Task<EmailTestHost> StartAsync(string? replyDomain = ReplyDomain)
    {
        var database = await PostgresTestDatabase.CreateAsync();
        var attachmentRoot = Path.Combine(Path.GetTempPath(), "notif-email-" + Guid.NewGuid().ToString("N"));

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [EmailSettings.InboundSecretKey] = InboundSecret,
            [EmailSettings.ReplyDomainKey] = replyDomain,
            [EmailSettings.AttachmentPathKey] = attachmentRoot,
            [EmailSettings.SenderKey] = $"Job Platform <{Sender}>",
            [InternalEmailEndpoint.TokenKey] = InternalToken,
        });
        builder.Services.AddDbContext<NotifDbContext>(o => o.UseNpgsql(database.ConnectionString));
        builder.Services.AddSingleton<IEmailAttachmentStore, LocalEmailAttachmentStore>();
        builder.Services.AddScoped<OutboundEmailQueue>();

        EmailTestHost? host = null;
        builder.Services.AddSingleton<IUserEmailLookup>(_ => host!.Users);

        var app = builder.Build();
        app.Use((context, next) =>
        {
            var user = context.Request.Headers["X-Test-User"].ToString();
            if (user.Length > 0)
            {
                var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user) };
                var role = context.Request.Headers["X-Test-Role"].ToString();
                if (role.Length > 0)
                    claims.Add(new Claim(ClaimTypes.Role, role));
                context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
            }

            return next(context);
        });
        app.MapInternalEmailEndpoint();
        app.MapInboundEmailEndpoint();
        app.MapEmailInboxEndpoints();
        await app.StartAsync();

        host = new EmailTestHost(database, app, attachmentRoot);
        return host;
    }

    /// <summary>A fresh context, so assertions read what was really stored.</summary>
    public NotifDbContext Db() => _database.Context();

    public Guid AddUser(string email)
    {
        var id = Guid.NewGuid();
        Users.Users[id] = email;
        return id;
    }

    public async Task<HttpResponseMessage> SendInternalAsync(object body, string? token = InternalToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/internal/email")
        {
            Content = JsonContent.Create(body),
        };
        if (token is not null)
            request.Headers.Authorization = new("Bearer", token);
        return await Client.SendAsync(request);
    }

    /// <summary>Sends application mail and returns the thread it went to.</summary>
    public async Task<Guid> OpenThreadAsync(Guid applicationId, string to, params string[] participants)
    {
        var response = await SendInternalAsync(new
        {
            to,
            subject = "Interview",
            html = "<p>See you at 9.</p>",
            applicationId,
            participants,
        });
        response.EnsureSuccessStatusCode();
        return (await ReadJsonAsync(response)).GetProperty("threadId").GetGuid();
    }

    public async Task<HttpResponseMessage> DeliverAsync(
        object payload,
        DateTimeOffset? signedAt = null,
        string secret = InboundSecret,
        string? timestampHeader = null)
    {
        var raw = JsonSerializer.SerializeToUtf8Bytes(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var timestamp = (signedAt ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/internal/email/inbound")
        {
            Content = new ByteArrayContent(raw),
        };
        request.Headers.Add(InboundEmailSecurity.TimestampHeader, timestampHeader ?? timestamp.ToString());
        request.Headers.Add(
            InboundEmailSecurity.SignatureHeader,
            InboundEmailSecurity.ComputeSignature(secret, timestamp, raw));
        return await Client.SendAsync(request);
    }

    public async Task<HttpResponseMessage> AsAsync(
        Guid? user, HttpMethod method, string path, object? body = null, string? role = null)
    {
        using var request = new HttpRequestMessage(method, "/api/notifications/email" + path);
        if (user is not null)
            request.Headers.Add("X-Test-User", user.ToString());
        if (role is not null)
            request.Headers.Add("X-Test-Role", role);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return await Client.SendAsync(request);
    }

    public static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        var text = Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync());
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
        await _database.DisposeAsync();
        if (Directory.Exists(AttachmentRoot))
            Directory.Delete(AttachmentRoot, recursive: true);
    }
}
